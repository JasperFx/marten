using System.IO;
using System.Linq;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Marten.Schema;
using Marten.Storage;
using Marten.Storage.Metadata;
using Weasel.Core;
using Weasel.Postgresql.Functions;

namespace Marten.Events.Schema;

    public class QuickAppendEventFunction : Function
    {
        private readonly EventGraph _events;

        public QuickAppendEventFunction(EventGraph events) : base(new DbObjectName(events.DatabaseSchemaName, "mt_quick_append_events"))
        {
            _events = events;
        }

        /// <summary>
        /// #6490: the name of a tag type's <c>varchar[]</c> parameter. The quick append operations bind the tag
        /// arrays by this name rather than by position, because the order of the tag types is not fixed between
        /// programs (discovered tag types follow <c>Type</c> hash codes).
        /// </summary>
        internal static string TagParameterName(ITagTypeRegistration tagType) => $"tag_{tagType.TableSuffix}_values";

        /// <summary>
        /// #6490: the name of the trailing optimistic-concurrency parameter. Once the tag arrays are bound by name,
        /// every argument after them has to be named too.
        /// </summary>
        internal const string ExpectedVersionParameterName = "expected_version";

        public override void WriteCreateStatement(Migrator migrator, TextWriter writer)
        {
            var streamIdType = _events.GetStreamIdDBType();
            var databaseSchema = _events.DatabaseSchemaName;

            var tenancyStyle = _events.TenancyStyle;

            var streamsWhere = "id = stream";

            if (tenancyStyle == TenancyStyle.Conjoined)
            {
                streamsWhere += " AND tenant_id = tenantid";
            }

            var table = new EventsTable(_events);
            var metadataColumns = "";
            var metadataParameters = "";
            var metadataValues = "";

            if (table.Columns.OfType<CausationIdColumn>().Any())
            {
                metadataColumns += ", " + CausationIdColumn.ColumnName;
                metadataParameters += ", causation_ids varchar[]";
                metadataValues += ", causation_ids[index]";
            }

            if (table.Columns.OfType<CorrelationIdColumn>().Any())
            {
                metadataColumns += ", " + CorrelationIdColumn.ColumnName;
                metadataParameters += ", correlation_ids varchar[]";
                metadataValues += ", correlation_ids[index]";
            }

            if (table.Columns.OfType<HeadersColumn>().Any())
            {
                metadataColumns += ", " + HeadersColumn.ColumnName;
                metadataParameters += ", headers jsonb[]";
                metadataValues += ", headers[index]";
            }

            if (table.Columns.OfType<UserNameColumn>().Any())
            {
                metadataColumns += ", " + UserNameColumn.ColumnName;
                metadataParameters += ", user_names varchar[]";
                metadataValues += ", user_names[index]";
            }

            // marten#6418: bare now(), never `now() at time zone 'utc'`, as in #5379. The latter strips the offset, and
            // the naive UTC wall-clock value is re-interpreted in the session's TimeZone when it is assigned to the
            // timestamptz column, so on a Europe/Berlin session the event was stamped an hour early. Invisible at
            // UTC. See quick_append_stamps_the_actual_instant.
            var timestampValue = "now()";
            if (_events.AppendMode == EventAppendMode.QuickWithServerTimestamps)
            {
                timestampValue = "timestamps[index]";
                // 9.0 (#default-flips): use the PG canonical long form so Weasel's
                // string-based schema diff doesn't false-positive on every comparison.
                metadataParameters += ", timestamps timestamp with time zone[]";
            }

            // Add tag type parameters: one varchar[] per registered tag type in TagTables mode, written to the
            // per-type tag tables below.
            //
            // #5896: in DcbStorageMode.HStore one hstore[] parallel to the events array, written to
            // mt_events.tags by the insert itself. This used to be a follow-up
            // `update mt_events set tags = ... where id = $1` per tagged event, and mt_events has no index on
            // id, so every tagged event scanned the whole table (a 62 ms decision at 1M events) and then
            // rewrote its row without HOT, the tags column being GIN-indexed.
            var tagParameters = "";
            var tagInserts = "";
            var tagColumn = "";
            var tagValue = "";
            if (_events.DcbStorageMode == DcbStorageMode.HStore && _events.TagTypes.Count > 0)
            {
                tagParameters = ", tag_hstores hstore[]";
                tagColumn = ", tags";
                tagValue = ", tag_hstores[index]";
            }

            if (_events.DcbStorageMode != DcbStorageMode.HStore)
            {
                foreach (var tagType in _events.TagTypes)
                {
                    var paramName = TagParameterName(tagType);
                    tagParameters += $", {paramName} varchar[]";

                    if (tenancyStyle == TenancyStyle.Conjoined)
                    {
                        tagInserts += $@"
		IF {paramName}[index] IS NOT NULL THEN
			INSERT INTO {EventTagTable.QualifiedNameFor(databaseSchema, tagType)} (value, tenant_id, seq_id) VALUES ({paramName}[index]::{PostgresqlTypeFor(tagType.SimpleType)}, tenantid, seq) ON CONFLICT DO NOTHING;
		END IF;";
                    }
                    else
                    {
                        tagInserts += $@"
		IF {paramName}[index] IS NOT NULL THEN
			INSERT INTO {EventTagTable.QualifiedNameFor(databaseSchema, tagType)} (value, seq_id) VALUES ({paramName}[index]::{PostgresqlTypeFor(tagType.SimpleType)}, seq) ON CONFLICT DO NOTHING;
		END IF;";
                    }
                }
            }

            // When EnableBigIntEvents is true, use bigint for version/sequence/return
            // to prevent integer overflow when sequences exceed int32 range (~2.1B)
            var intType = _events.EnableBigIntEvents ? "bigint" : "int";
            var returnType = _events.EnableBigIntEvents ? "bigint[]" : "int[]";

            // #4596 Phase 1 Session 2: per-tenant sequence pick.
            // - When UseTenantPartitionedEvents is OFF (today's behavior): nextval
            //   the single store-global mt_events_sequence.
            // - When ON: look up the partition_suffix for this tenant in
            //   mt_tenant_partitions ONCE at the very top of the function — before
            //   any INSERTs against the partitioned tables — so an unregistered
            //   tenant surfaces a clean MT002 error instead of PG's opaque
            //   "no partition of relation mt_events found for row" (23514) on the
            //   first insert. Then the per-event step is a cheap EXECUTE …
            //   nextval against the pre-built sequence name. Dynamic SQL via
            //   EXECUTE is needed because the sequence name varies per tenant;
            //   format(%I) handles the identifier quoting safely.
            string sequenceDecl;
            string sequenceResolveUpFront;
            string sequencePickPerEvent;
            if (_events.UseTenantPartitionedEvents)
            {
                var tenantsTable = _events.Options.TenantPartitions!.TenantsTableName;
                sequenceDecl = @"
    tenant_seq_suffix varchar;
    tenant_seq_name varchar;";
                sequenceResolveUpFront = $@"
    select partition_suffix into tenant_seq_suffix from {tenantsTable} where partition_value = tenantid;
    if tenant_seq_suffix IS NULL then
        RAISE EXCEPTION 'Tenant ''%'' has no registered partition. Call AddMartenManagedTenantsAsync before appending events.', tenantid USING ERRCODE = 'MT002';
    end if;
    tenant_seq_name := format('%I.%I', '{databaseSchema}', 'mt_events_sequence_' || tenant_seq_suffix);
";
                sequencePickPerEvent = "        execute 'select nextval(''' || tenant_seq_name || ''')' into seq;";
            }
            else
            {
                sequenceDecl = string.Empty;
                sequenceResolveUpFront = string.Empty;
                sequencePickPerEvent = $"        seq := nextval('{databaseSchema}.mt_events_sequence');";
            }

            // #4614 (#4596 Phase 1 Session 4): the bulk function is the path for
            // *every* event append — including the FetchForWriting /
            // AppendOptimistic / AppendExclusive shapes that pass a
            // caller-supplied ExpectedVersionOnServer. Take it as an optional
            // trailing parameter, default NULL (no check) so previously generated
            // call sites still match the signature, and raise MT003 on mismatch
            // so QuickAppendEventsOperationBase.TryTransform can surface it as
            // EventStreamUnexpectedMaxEventIdException — the same exception type
            // the rich path's UpdateStreamVersion already throws.
            //
            // #4765: emitted unconditionally now (was gated on
            // UseTenantPartitionedEvents). The non-partitioned Quick +
            // ExpectedVersion path used to take a per-event UpdateStreamVersion +
            // QuickAppendEventWithVersion route where the OCC check was C#-side
            // (RecordsAffected). On a concurrent loser the per-event INSERT still
            // fired nextval('mt_events_sequence') before the 23505 raised, and
            // nextval is non-transactional — leaving a permanent gap that stalls
            // the async daemon's high-water detector forever (#4749). Routing
            // every Quick append through this function, which checks the version
            // BEFORE any nextval, closes that gap for the non-partitioned store
            // exactly as it already does for the partitioned one.
            //
            // Emit the parameter type + DEFAULT in PostgreSQL's already-canonical
            // form. pg_get_functiondef (what Weasel's function-diff reads back)
            // rewrites a declared `int` parameter to `integer` and renders a bare
            // `DEFAULT NULL` as `DEFAULT NULL::<type>`. Weasel's CanonicizeSql does
            // NOT normalize either, so emitting `int DEFAULT NULL` here would
            // produce a perpetual "Update" delta (non-idempotent schema). Matching
            // pg's rendering up front keeps the function idempotent. This also
            // fixes the same latent non-idempotency the #4614 partitioned function
            // carried (it emitted `{intType} DEFAULT NULL`); existing partitioned
            // DBs converge cleanly because pg had already stored the canonical form.
            // #6051: a stream created here, by an append to a new id, has to claim its identity in
            // mt_streams_identity the way StartStream's dedicated insert does, or its id can be reused once it is
            // archived. A plain insert, so an id that was claimed already is refused (23505 on mt_streams_identity,
            // which QuickAppendEventsOperationBase reports as ExistingStreamIdCollisionException).
            var identityClaim = "";
            if (_events.EnableStrictStreamIdentityEnforcement)
            {
                identityClaim = tenancyStyle == TenancyStyle.Conjoined
                    ? $@"
		insert into {databaseSchema}.{StreamIdentityEnforcementTable.TableName} (tenant_id, id) values (tenantid, stream);"
                    : $@"
		insert into {databaseSchema}.{StreamIdentityEnforcementTable.TableName} (id) values (stream);";
            }

            var expectedVersionParamType = _events.EnableBigIntEvents ? "bigint" : "integer";
            var expectedVersionParameter =
                $", {ExpectedVersionParameterName} {expectedVersionParamType} DEFAULT NULL::{expectedVersionParamType}";
            // #6066: the stream row is locked when its version is read, before any event is inserted, on
            // every append. Without it, each appender's event INSERT took a FOR KEY SHARE lock on the row
            // through the mt_events foreign key and only then asked for the row lock in the trailing UPDATE.
            // Two appenders to one stream could each hold the shared lock and wait for the other to release
            // it, and a FetchForExclusiveWriting queued on the row for FOR UPDATE became part of the same
            // cycle, so PostgreSQL broke the deadlock by failing one of them (40P01). Taking the lock first
            // makes appenders and exclusive fetches wait their turn on one lock, and an appender that waited
            // reads the version its predecessor committed.
            //
            // FOR NO KEY UPDATE is the lock the trailing UPDATE takes anyway, and it does not block the
            // FOR KEY SHARE that inserting events into this stream needs. UseExclusiveLockOnConcurrentAppends
            // keeps its stronger FOR UPDATE.
            var streamLock = _events.UseExclusiveLockOnConcurrentAppends ? "for update" : "for no key update";
            var versionSelect =
                $"select version, is_archived into event_version, stream_is_archived from {databaseSchema}.mt_streams where {streamsWhere} {streamLock};";
            var expectedVersionCheck = $@"
    if expected_version IS NOT NULL then
        -- COALESCE turns the NULL we get for a brand-new stream into 0, so a
        -- FetchForWriting against a non-existent stream (which sets
        -- ExpectedVersionOnServer = 0) and a StartStream(id, version: 0) both
        -- land on the new-stream branch instead of mis-firing the guard.
        {versionSelect}
        if COALESCE(event_version, 0) != expected_version then
            RAISE EXCEPTION 'Stream version mismatch on ''%'': expected %, actual %', stream, expected_version, COALESCE(event_version, 0) USING ERRCODE = 'MT003';
        end if;
    else
        {versionSelect}
    end if;
";

            writer.WriteLine($@"
CREATE OR REPLACE FUNCTION {Identifier}(stream {streamIdType}, stream_type varchar, tenantid varchar, event_ids uuid[], event_types varchar[], dotnet_types varchar[], bodies jsonb[], bdatas bytea[]{metadataParameters}{tagParameters}{expectedVersionParameter}) RETURNS {returnType} AS $$
DECLARE
	event_version {intType};
	stream_is_archived boolean;
	event_type varchar;
	event_id uuid;
	body jsonb;
	index int;
	seq {intType};
    actual_tenant varchar;
    is_new_stream boolean := false;
	return_value {returnType};{sequenceDecl}
BEGIN{sequenceResolveUpFront}{expectedVersionCheck}
	if event_version IS NULL then
		event_version = 0;
		is_new_stream := true;
		-- #5456 follow-up: insert the FINAL version straight away rather than 0 plus a
		-- trailing UPDATE of the row we just wrote in this same transaction. That UPDATE
		-- is a second heap tuple + WAL record per stream creation for no observable gain
		-- -- nothing outside this transaction can see the intermediate 0. The trailing
		-- UPDATE below is skipped for this branch via is_new_stream.
		insert into {databaseSchema}.mt_streams (id, type, version, timestamp, tenant_id) values (stream, stream_type, COALESCE(array_length(event_ids, 1), 0), now(), tenantid);{identityClaim}
    else
        if stream_is_archived then
            RAISE EXCEPTION 'Attempted to append event to archived stream with Id ''%''.', stream USING ERRCODE = 'MT001';
        end if;
        if tenantid IS NOT NULL then
            select tenant_id into actual_tenant from {databaseSchema}.mt_streams where {streamsWhere};
            if actual_tenant != tenantid then
                RAISE EXCEPTION 'The tenantid does not match the existing stream';
            end if;
        end if;
	end if;

	index := 1;
	-- #5062: array_length('{{}}', 1) is NULL in PostgreSQL, not 0, so a call with an
	-- empty event array used to return ARRAY[NULL] -- a bigint[] whose only element
	-- is NULL, which Npgsql cannot read into long[] ('Cannot read a non-nullable
	-- collection of elements because the returned array contains nulls'). COALESCE
	-- makes the empty case mean what it says: zero events appended, so the final
	-- version is the stream's current version.
	return_value := ARRAY[event_version + COALESCE(array_length(event_ids, 1), 0)];

	foreach event_id in ARRAY event_ids
	loop
{sequencePickPerEvent}
		return_value := array_append(return_value, seq);

	    event_version := event_version + 1;
		event_type = event_types[index];
		body = bodies[index];

		-- #4515 / #4578 / Phase 2: bdatas[index] carries the binary payload
		-- for events opted in to binary serialization (NULL otherwise).
		-- bodies[index] is the {{}} JSON placeholder for those events so the
		-- existing data jsonb NOT NULL constraint stays intact.
		insert into {databaseSchema}.mt_events
			(seq_id, id, stream_id, version, data, bdata, type, tenant_id, timestamp, {SchemaConstants.DotNetTypeColumn}, is_archived{metadataColumns}{tagColumn})
		values
			(seq, event_id, stream, event_version, body, bdatas[index], event_type, tenantid, {timestampValue}, dotnet_types[index], FALSE{metadataValues}{tagValue});
{tagInserts}
		index := index + 1;
	end loop;

	-- A brand-new stream already carries its final version from the insert above, so the
	-- UPDATE is only needed when we appended onto a stream that already existed.
	--
	-- #5539: and only when we actually appended something. With ZERO events this was a BLIND write-back
	-- of the version read at the top of the function, and under READ COMMITTED that is a lost update: the
	-- UPDATE waits on a concurrent appender's row lock, the winner commits, the WHERE clause is
	-- re-evaluated against the new row, and `set version = <the stale value>` lands -- leaving
	-- mt_streams.version BELOW the stream's own events. Every later append then computes a version that
	-- already exists and dies on pk_mt_events_stream_and_version, forever, until the row is repaired by
	-- hand. A non-empty call cannot do this: its first INSERT collides with the winner on that same
	-- primary key and rolls the whole thing back, which is why only the empty case was exposed.
	--
	-- Two independent guards, because either alone would have been enough and the cost of both is nil:
	--   * the append count -- appending nothing has nothing to write, so the correct number of statements
	--     is zero rather than one that happens to be harmless;
	--   * greatest(), so the write-back can never LOWER a stream's version whoever calls it. An append
	--     only ever moves a version forward, so this is a no-op on every correct path and a backstop on
	--     any future caller that reads the version and then writes it back.
	if not is_new_stream and COALESCE(array_length(event_ids, 1), 0) > 0 then
		update {databaseSchema}.mt_streams set version = greatest(version, event_version), timestamp = now() where {streamsWhere};
	end if;

	return return_value;
END
$$ LANGUAGE plpgsql;
");
        }

        private static string PostgresqlTypeFor(System.Type simpleType)
        {
            if (simpleType == typeof(string)) return "text";
            if (simpleType == typeof(System.Guid)) return "uuid";
            if (simpleType == typeof(int)) return "integer";
            if (simpleType == typeof(long)) return "bigint";
            if (simpleType == typeof(short)) return "smallint";

            // #6341: the array element is TagValueCodec's yyyy-MM-dd, which ::date reads under every DateStyle
            if (simpleType == typeof(System.DateOnly)) return "date";

            return "text";
        }

    }
