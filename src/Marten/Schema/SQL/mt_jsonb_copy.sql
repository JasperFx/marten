CREATE OR REPLACE FUNCTION {databaseSchema}.mt_jsonb_copy(jsonb, text[], text[])
    RETURNS jsonb
    LANGUAGE plpgsql
AS $function$
DECLARE
    retval ALIAS FOR $1;
    src_path ALIAS FOR $2;
    dst_path ALIAS FOR $3;
    tmp_value jsonb;
BEGIN
    tmp_value = retval #> src_path;
    -- GH-6437: a source the document does not hold is SQL NULL here, and jsonb_set is strict, so
    -- passing it on would null the whole document. Leave the document as it is instead.
    IF tmp_value IS NULL THEN
        RETURN retval;
    END IF;
    retval = {databaseSchema}.mt_jsonb_fix_null_parent(retval, dst_path);
    RETURN jsonb_set(retval, dst_path, tmp_value::jsonb, TRUE);
END;
$function$;
