namespace CaeManager.Migrations.PostgreSQL.Migrations;

/// <summary>Conserva las políticas, los permisos de columna y todos los filtros posteriores de lectura.</summary>
internal static class EleccionEmpresaInbound
{
    internal static string Cambiar(bool revertir) => PropietarioFuncionesInbound.Comprobar + "\n"
        + Editar("consentimiento_lectura_inmutable()", Alta, AltaConEleccion, revertir)
        + Editar("app_inbound_documentos_del_contrato(uuid,uuid,uuid,uuid)", Unica, Elegida, revertir)
        + Editar("app_inbound_autorizacion_del_contrato(uuid)", Resumen, ResumenElegida, revertir);

    private const string Alta = "IF TG_OP = 'INSERT' THEN";
    private const string AltaConEleccion = """
        IF TG_OP = 'UPDATE' AND NEW."EmpresaId" IS DISTINCT FROM OLD."EmpresaId" THEN
            RAISE EXCEPTION 'Para cambiar de Empresa propia hay que revocar y volver a consentir.'
                USING ERRCODE = 'check_violation';
        END IF;
        IF TG_OP = 'INSERT' THEN
            IF NEW."EmpresaId" IS NOT NULL THEN
                PERFORM 1 FROM public."Empresas" e
                 WHERE e."TenantId" = NEW."TenantId" AND e."Id" = NEW."EmpresaId"
                   AND e."EsPropia" AND NOT e."EstaEliminado" FOR SHARE;
                IF NOT FOUND THEN
                    RAISE EXCEPTION 'La Empresa propia elegida no está disponible.'
                        USING ERRCODE = 'check_violation';
                END IF;
            END IF;
        """;

    // Justo antes de este predicado ya se exige una Empresa propia viva del Tenant propietario.
    private const string Unica = """
        (SELECT count(*) FROM public."Empresas" e2
                         WHERE e2."TenantId" = p_tenant AND e2."EsPropia" AND NOT e2."EstaEliminado") = 1
        """;
    private const string Elegida = """
        EXISTS (SELECT FROM public."ConsentimientosLecturaDocumental" co
                         WHERE co."TenantId" = p_tenant AND co."RevocadoEnUtc" IS NULL
                           AND co."EmpresaId" = d."EmpresaId")
        """;

    private const string Resumen = """SELECT c."Id", c."FechaInicio", NULL::date, false, true, true,""";
    private const string ResumenElegida = """
        SELECT c."Id", c."FechaInicio", NULL::date, false, true,
               EXISTS (SELECT FROM public."ConsentimientosLecturaDocumental" co
                         JOIN public."Empresas" e ON e."TenantId" = co."TenantId" AND e."Id" = co."EmpresaId"
                        WHERE co."TenantId" = l.tenant_contratista AND co."Id" = l.consentimiento_id
                          AND co."RevocadoEnUtc" IS NULL AND e."EsPropia" AND NOT e."EstaEliminado"),
        """;

    private static string Editar(string firma, string antes, string despues, bool revertir) => ($$"""
        DO $cambio$
        DECLARE
            funcion regprocedure := 'public.{{firma}}'::regprocedure;
            cuerpo text := pg_catalog.pg_get_functiondef(funcion);
            origen text := $texto${{(revertir ? despues : antes)}}$texto$;
            destino text := $texto${{(revertir ? antes : despues)}}$texto$;
        BEGIN
            IF strpos(cuerpo, chr(13) || chr(10)) > 0 THEN
                origen := replace(origen, chr(10), chr(13) || chr(10));
                destino := replace(destino, chr(10), chr(13) || chr(10));
            END IF;
            IF (length(cuerpo) - length(replace(cuerpo, origen, ''))) / length(origen) <> 1
               OR EXISTS (SELECT FROM pg_catalog.pg_proc WHERE oid = funcion AND proowner <> current_user::regrole) THEN
                RAISE EXCEPTION 'No se reconoce la función % del propietario de la migración.', funcion;
            END IF;
            EXECUTE replace(cuerpo, origen, destino);
        END
        $cambio$;
        """ + "\n").ReplaceLineEndings("\n");
}
