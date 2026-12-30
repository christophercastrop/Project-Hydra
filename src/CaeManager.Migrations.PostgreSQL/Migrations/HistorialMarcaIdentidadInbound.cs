namespace CaeManager.Migrations.PostgreSQL.Migrations;

public partial class HistorialMarcaIdentidadInbound
{
    private static string Aplicar => Cambiar(revertir: false);
    private static string Revertir => Cambiar(revertir: true);

    // Solo DatosAntes del Tenant propietario. La traza del Tenant beneficiario enumera
    // las claves de v_despues, que sigue sin recibir la marca, ni siquiera como nulo.
    private static string Cambiar(bool revertir) => PropietarioFuncionesInbound.Comprobar + "\n" + $$"""
        DO $historial$
        DECLARE
            cuerpo text;
            paso record;
            origen text;
            destino text;
        BEGIN
            SELECT pg_catalog.pg_get_functiondef(p.oid) INTO STRICT cuerpo
              FROM pg_catalog.pg_proc p
             WHERE p.oid = 'public.app_inbound_tce_corregir_trabajador(uuid,uuid,uuid,text,text,text,text,uuid[],uuid[],text,uuid)'::regprocedure
               AND pg_catalog.pg_get_userbyid(p.proowner) = current_user AND p.prosecdef;

            FOR paso IN SELECT * FROM (VALUES
                ($a$t."Puesto", t."Version" INTO v_actual$a$,
                 $b$t."Puesto", t."Version", t."MarcaExtranjeroCobrable" INTO v_actual$b$),
                ($a$v_antes := v_antes || pg_catalog.jsonb_build_object('Dni', v_actual."Dni");$a$,
                 $b$v_antes := v_antes || pg_catalog.jsonb_build_object('Dni', v_actual."Dni")
                    || CASE WHEN v_actual."MarcaExtranjeroCobrable" IS NULL THEN '{}'::jsonb
                            ELSE pg_catalog.jsonb_build_object('MarcaExtranjeroCobrable', v_actual."MarcaExtranjeroCobrable") END;$b$)
            ) AS cambios(anterior, nuevo) LOOP
                origen := paso.{{(revertir ? "nuevo" : "anterior")}};
                destino := paso.{{(revertir ? "anterior" : "nuevo")}};
                IF pg_catalog.array_length(pg_catalog.string_to_array(cuerpo, origen), 1) IS DISTINCT FROM 2 THEN
                    RAISE EXCEPTION 'Definición inesperada de la corrección de identidad Inbound';
                END IF;
                cuerpo := pg_catalog.replace(cuerpo, origen, destino);
            END LOOP;
            EXECUTE cuerpo;
        END
        $historial$;
        """;
}
