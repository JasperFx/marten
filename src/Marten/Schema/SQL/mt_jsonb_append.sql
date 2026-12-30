CREATE OR REPLACE FUNCTION {databaseSchema}.mt_jsonb_append(jsonb, text[], jsonb, boolean, jsonb default null::jsonb)
    RETURNS jsonb
    LANGUAGE plpgsql
AS $function$
DECLARE
    retval ALIAS FOR $1;
    location ALIAS FOR $2;
    val ALIAS FOR $3;
    if_not_exists ALIAS FOR $4;
    patch_expression ALIAS FOR $5;
    tmp_value jsonb;
BEGIN
    tmp_value = retval #> location;
    -- GH-6384: a member the stored JSON doesn't have (or holds as null) becomes an array of the one element
    IF tmp_value IS NULL OR jsonb_typeof(tmp_value) = 'null' THEN
        retval = jsonb_set(retval, location, jsonb_build_array(val), TRUE);
    ELSIF jsonb_typeof(tmp_value) = 'array' THEN
        -- jsonb || joins two arrays, so an element that is an array itself is added as an array of the one element.
        -- @> asks for a part of an array in any order, so such an element is looked for by equality
        CASE
            WHEN NOT if_not_exists THEN
                retval = jsonb_set(retval, location, tmp_value || jsonb_build_array(val), FALSE);
            WHEN patch_expression IS NULL AND jsonb_typeof(val) = 'array' THEN
                IF NOT EXISTS (SELECT 1 FROM jsonb_array_elements(tmp_value) AS elem WHERE elem = val) THEN
                    retval = jsonb_set(retval, location, tmp_value || jsonb_build_array(val), FALSE);
                END IF;
            WHEN patch_expression IS NULL AND jsonb_typeof(val) = 'object' AND NOT tmp_value @> jsonb_build_array(val) THEN
                retval = jsonb_set(retval, location, tmp_value || jsonb_build_array(val), FALSE);
            WHEN patch_expression IS NULL AND jsonb_typeof(val) <> 'object' AND NOT tmp_value @> val THEN
                retval = jsonb_set(retval, location, tmp_value || jsonb_build_array(val), FALSE);
            WHEN patch_expression IS NOT NULL AND jsonb_typeof(patch_expression) = 'array' AND jsonb_array_length(patch_expression) = 0 THEN
                retval = jsonb_set(retval, location, tmp_value || jsonb_build_array(val), FALSE);
            ELSE NULL;
            END CASE;
    END IF;
    RETURN retval;
END;
$function$;
