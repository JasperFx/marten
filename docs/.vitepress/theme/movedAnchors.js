// Redirects in docs/public/_redirects can't see the #anchor part of a URL, so an old link such as
// /events/projections/async-daemon#error-handling arrives at the first page of the section it was split into. This sends
// it on to the page that has the anchor now. When you split a page, add its anchors here, grouped by their new page.
const movedAnchors = {
  '/events/async-daemon/': {
    '/events/async-daemon/high-water-mark': [
      'sequence-gaps-and-the-high-water-mark',
      'events-that-commit-late',
      'skip-tracking'
    ],
    '/events/async-daemon/errors': [
      'error-handling',
      'parking-a-failing-identity',
      'daemon-logging'
    ],
    '/events/async-daemon/tuning': [
      'daemon-connection-governors',
      'bounding-daemon-memory-with-per-tenant-agents',
      'the-tenant-load-budget',
      'choosing-a-budget',
      'one-batch-at-a-time-per-projection',
      'what-is-not-governed',
      'waking-the-daemon-with-listen-notify',
      'daemon-settings-reference'
    ],
    '/events/async-daemon/operations': [
      'accessing-the-executing-async-daemon',
      'command-line-support',
      'the-floor-action',
      'graceful-shutdown-and-the-drain-timeout',
      'what-a-drain-actually-does',
      'migrating-a-projection-from-inline-to-async'
    ],
    '/events/async-daemon/monitoring': [
      'diagnostics',
      'open-telemetry-and-metrics',
      'high-water-mark',
      'extended-progression-tracking',
      'why-a-shard-is-down',
      'what-extended-progression-actually-costs'
    ],
    '/events/async-daemon/reading-async-data': [
      'querying-for-non-stale-data',
      'returning-stale-data-instead-of-throwing-on-timeout',
      'reading-your-own-writes'
    ],
    '/events/projections/testing': [
      'testing-async-projections',
      'accessing-the-daemon-from-ihost'
    ]
  },
  '/multi-tenancy/database-per-tenant': {
    '/multi-tenancy/': [
      'tenant-id-case-sensitivity'
    ],
    '/multi-tenancy/sharded': [
      'sharded-multi-tenancy-with-database-pooling',
      'configuration',
      'tenant-assignment-strategies',
      'hash-assignment-default',
      'smallest-database-assignment',
      'explicit-assignment',
      'custom-strategy',
      'database-registry-tables',
      'admin-api',
      'adding-tenants',
      'managing-the-database-pool',
      'implicit-assignment',
      'assigned-shard-not-found',
      'async-daemon-support'
    ],
    '/multi-tenancy/managing-databases': [
      'synchronous-sessions-and-tenants-that-are-not-cached-yet',
      'dynamically-applying-changes-to-tenants-databases',
      'administering-multiple-databases',
      'querying-across-all-databases'
    ]
  },
  '/multi-tenancy/documents': {
    '/multi-tenancy/partitioning': [
      'partitioning-by-tenant',
      'marten-managed-table-partitioning-by-tenant',
      'partitioning-your-own-tables-by-tenant'
    ],
    '/multi-tenancy/row-level-security': [
      'row-level-security',
      'enable-for-the-whole-store',
      'per-document-overrides',
      'reconfiguring-and-rolling-back',
      'limitations'
    ]
  },
  '/multi-tenancy/events': {
    '/multi-tenancy/event-partitioning': [
      'per-tenant-event-partitioning',
      'what-you-get-automatically',
      'constraints',
      'registering-tenants',
      'global-projections',
      'dropping-tenants',
      'removing-tenants-at-runtime',
      'migrating-an-existing-conjoined-store'
    ]
  },
  '/events/archiving': {
    '/events/archive-partitioning': [
      'hot-cold-storage-partitioning',
      'what-it-costs',
      'strict-stream-identity-after-archive'
    ],
    '/events/deleting-streams': [
      'deleting-a-stream-permanently'
    ]
  },
  '/events/projections/multi-stream-projections': {
    '/events/projections/multi-stream-recipes': [
      'a-single-global-document',
      'under-conjoined-tenancy',
      'events-that-cover-a-range-of-documents',
      'when-a-hand-written-projection-is-still-the-answer',
      'time-based-segmentation-monthly-activity-per-account',
      'events',
      'read-model',
      'projection',
      'registration',
      'how-it-works'
    ],
    '/events/projections/custom-grouping': [
      'custom-grouper',
      'grouping-events-when-the-aggregate-id-is-not-on-the-event',
      'pattern-1-resolve-the-aggregate-id-through-an-inline-lookup-projection',
      'example',
      'pattern-2-keep-the-linked-single-stream-ids-on-the-projected-document-then-query-by-containment',
      'example-1',
      'pattern-4-batch-aware-grouper-with-in-memory-lookup-plus-db-fallback',
      'example-2',
      'pattern-3-emit-a-derived-event-that-contains-the-group-key-using-live-aggregation-plus-the-aggregate-handler-workflow',
      'example-3'
    ],
    '/events/projections/fan-out': [
      'event-fan-out-rules',
      'fanning-out-before-grouping',
      'using-custom-grouper-with-fan-out-feature-for-event-projections',
      'the-scenario',
      'custom-projection-with-custom-grouper',
      'fan-out-using-custom-grouper',
      'utilizing-the-withdata-extension-method'
    ]
  }
}

export function followMovedAnchor(location) {
  const pages = movedAnchors[location.pathname.replace(/(index)?\.html$/, '')]
  const anchor = decodeURIComponent(location.hash.slice(1))
  if (!pages || !anchor) return

  const page = Object.keys(pages).find(x => pages[x].includes(anchor))
  if (page) location.replace(`${page}${location.search}#${anchor}`)
}
