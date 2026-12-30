CREATE OR REPLACE FUNCTION {databaseSchema}.mt_jsonb_patch(jsonb, jsonb)
    RETURNS jsonb
    LANGUAGE plpgsql
AS $function$
DECLARE
    retval ALIAS FOR $1;
    patchset ALIAS FOR $2;
    patch jsonb;
    patch_path text[];
    patch_expression jsonb;
    value jsonb;
BEGIN
    FOR patch IN SELECT * from jsonb_array_elements(patchset)
    LOOP
        -- GH-6438: a path whose segments hold a '.' (a dictionary key such as 'north.east') also comes as its
        -- segments joined by the ASCII unit separator, which must not be split at the '.' again
        IF patch ? 'path_segments' THEN
            patch_path = string_to_array(patch->>'path_segments', chr(31));
        ELSE
            patch_path = {databaseSchema}.mt_jsonb_path_to_array((patch->>'path')::text, '\.');
        END IF;

        patch_expression = null;
        IF (patch->>'type') IN ('remove', 'append_if_not_exists', 'insert_if_not_exists') AND (patch->>'expression') IS NOT NULL THEN
            patch_expression = jsonb_path_query_array(retval #> patch_path, (patch->>'expression')::jsonpath);
        END IF;

        CASE patch->>'type'
            WHEN 'set' THEN
                retval = jsonb_set(retval, patch_path, (patch->'value')::jsonb, TRUE);
            WHEN 'delete' THEN
                retval = retval#-patch_path;
            WHEN 'append' THEN
                retval = {databaseSchema}.mt_jsonb_append(retval, patch_path, (patch->'value')::jsonb, FALSE);
            WHEN 'append_if_not_exists' THEN
                retval = {databaseSchema}.mt_jsonb_append(retval, patch_path, (patch->'value')::jsonb, TRUE, patch_expression);
            WHEN 'append_key_value' THEN
                retval = {databaseSchema}.mt_jsonb_append_key_value(retval, patch_path, (patch->'key_value')::jsonb, FALSE);
            WHEN 'append_key_value_if_not_exists' THEN
                retval = {databaseSchema}.mt_jsonb_append_key_value(retval, patch_path, (patch->'key_value')::jsonb, TRUE);
            WHEN 'insert' THEN
                retval = {databaseSchema}.mt_jsonb_insert(retval, patch_path, (patch->'value')::jsonb, (patch->>'index')::integer, FALSE);
            WHEN 'insert_if_not_exists' THEN
                retval = {databaseSchema}.mt_jsonb_insert(retval, patch_path, (patch->'value')::jsonb, (patch->>'index')::integer, TRUE, patch_expression);
            WHEN 'remove' THEN
                -- GH-6383 / GH-6406: both forms honour the action. The default RemoveFirst (0) takes only the
                -- first element equal to the value, or the first element the predicate matches; RemoveAll (1)
                -- takes every one. A predicate's matches come back in array order, so removing the first
                -- element equal to the first match removes the first matching position.
                IF COALESCE((patch->>'action')::integer, 0) = 0 THEN
                    IF (patch->>'expression') IS NOT NULL THEN
                        retval = {databaseSchema}.mt_jsonb_remove_first(retval, patch_path, patch_expression->0);
                    ELSE
                        retval = {databaseSchema}.mt_jsonb_remove_first(retval, patch_path, (patch->'value')::jsonb);
                    END IF;
                ELSE
                    -- mt_jsonb_remove takes an array as the list of elements to remove, so a single element goes in
                    -- as a list of one. It can be an array itself
                    retval = {databaseSchema}.mt_jsonb_remove(retval, patch_path, COALESCE(patch_expression, jsonb_build_array((patch->'value')::jsonb)));
                END IF;
            WHEN 'remove_key' THEN
                retval = {databaseSchema}.mt_jsonb_remove_key(retval, patch_path, (patch->>'key'));
            WHEN 'duplicate' THEN
                retval = {databaseSchema}.mt_jsonb_duplicate(retval, patch_path, (patch->'targets')::jsonb);
            WHEN 'rename' THEN
                retval = {databaseSchema}.mt_jsonb_move(retval, patch_path, (patch->>'to')::text);
            WHEN 'increment' THEN
                retval = {databaseSchema}.mt_jsonb_increment(retval, patch_path, (patch->>'increment')::numeric);
            WHEN 'increment_float' THEN
                retval = {databaseSchema}.mt_jsonb_increment(retval, patch_path, (patch->>'increment')::numeric);
            ELSE NULL;
        END CASE;
    END LOOP;
    RETURN retval;
END;
$function$;
