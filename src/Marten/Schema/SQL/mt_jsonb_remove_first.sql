CREATE OR REPLACE FUNCTION {databaseSchema}.mt_jsonb_remove_first(jsonb, text[], jsonb)
    RETURNS jsonb
    LANGUAGE plpgsql
AS $function$
DECLARE
    retval ALIAS FOR $1;
    location ALIAS FOR $2;
    val ALIAS FOR $3;
    tmp_value jsonb;
    elm_index integer;
BEGIN
    tmp_value = retval #> location;
    IF tmp_value IS NOT NULL AND jsonb_typeof(tmp_value) = 'array' THEN
        SELECT t.position - 1 INTO elm_index
        FROM jsonb_array_elements(tmp_value) WITH ORDINALITY AS t(elem, position)
        WHERE t.elem = val
        ORDER BY t.position
        LIMIT 1;

        IF elm_index IS NOT NULL THEN
            retval = retval #- (location || elm_index::text);
        END IF;
    END IF;
    RETURN retval;
END;
$function$;
