namespace CaeManager.Migrations.PostgreSQL.Migrations;

/// <summary>Después del cambio de modelo de B037 en Up y antes de deshacerlo en Down.</summary>
internal static class RectificacionEntradaInbound
{
    public static string Aplicar => PropietarioFuncionesInbound.Comprobar + "\n" + """
        CREATE FUNCTION public.app_comprobar_rectificacion_entrada() RETURNS trigger
        LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog, pg_temp AS $f$
        BEGIN
            -- La misma clave de RegistroAccesoRepository. Una salida real que se acaba
            -- de confirmar impide rectificar, también si se inserta sin el manejador.
            PERFORM pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(
                'app.registro_acceso_trabajador_centro:' || NEW."TenantId"::text || ':' || NEW."CentroId"::text
                || ':' || NEW."TenantOrigenId"::text || ':' || NEW."TrabajadorOrigenId"::text, 0));
            IF NOT EXISTS (
                SELECT FROM public."RegistrosAcceso" e
                 WHERE e."TenantId" = NEW."TenantId" AND e."Id" = NEW."EntradaRectificadaId"
                   AND e."Tipo" = 'Entrada' AND e."CentroId" = NEW."CentroId"
                   AND e."ContratoAccesoId" = NEW."ContratoAccesoId" AND e."CredencialId" = NEW."CredencialId"
                   AND e."EmpresaContratistaId" = NEW."EmpresaContratistaId" AND e."SujetoNombre" = NEW."SujetoNombre"
                   AND e."TenantOrigenId" = NEW."TenantOrigenId" AND e."TrabajadorOrigenId" = NEW."TrabajadorOrigenId"
                   AND e."ParticipacionContratoAccesoId" = NEW."ParticipacionContratoAccesoId"
                   AND e."Id" = (SELECT u."Id" FROM public."RegistrosAcceso" u
                                  WHERE u."TenantId" = e."TenantId" AND u."CentroId" = e."CentroId"
                                    AND u."TenantOrigenId" = e."TenantOrigenId" AND u."TrabajadorOrigenId" = e."TrabajadorOrigenId"
                                    AND u."Tipo" <> 'Rectificacion'
                                    AND NOT EXISTS (SELECT FROM public."RegistrosAcceso" cr
                                                     WHERE cr."TenantId" = u."TenantId" AND cr."EntradaRectificadaId" = u."Id")
                                  ORDER BY u."OcurridoEnUtc" DESC, u."HoraCorregida" DESC, u."RegistradoEnUtc" DESC, u."Id" DESC
                                  LIMIT 1)) THEN
                RAISE EXCEPTION 'B037: entrada no disponible.';
            END IF;
            RETURN NEW;
        END;
        $f$;
        REVOKE ALL ON FUNCTION public.app_comprobar_rectificacion_entrada() FROM PUBLIC;
        CREATE TRIGGER "TR_RegistrosAcceso_Rectificacion" BEFORE INSERT ON public."RegistrosAcceso"
            FOR EACH ROW WHEN (NEW."Tipo" = 'Rectificacion')
            EXECUTE FUNCTION public.app_comprobar_rectificacion_entrada();

        """ + ActualizarLectura(revertir: false);

    public static string Revertir => PropietarioFuncionesInbound.Comprobar + "\n" + """
        LOCK TABLE public."RegistrosAcceso" IN ACCESS EXCLUSIVE MODE;
        DO $b037$
        BEGIN
            IF EXISTS (SELECT FROM public."RegistrosAcceso" WHERE "Tipo" = 'Rectificacion') THEN
                RAISE EXCEPTION 'B037: la reversión perdería rectificaciones.';
            END IF;
        END;
        $b037$;
        DROP TRIGGER "TR_RegistrosAcceso_Rectificacion" ON public."RegistrosAcceso";
        DROP FUNCTION public.app_comprobar_rectificacion_entrada();

        """ + ActualizarLectura(revertir: true);

    // Los dos disparadores de sucesos y el cotejo de una credencial reemitida calculan
    // el último movimiento en SQL. Deben excluir la rectificación y su original igual
    // que MovimientosEfectivos, incluso si el corte es anterior a la rectificación.
    private static string ActualizarLectura(bool revertir) => $$"""
        DO $b037$
        DECLARE
            paso record;
            original text;
            anterior text;
            siguiente text;
        BEGIN
            FOR paso IN SELECT * FROM (VALUES
                ('public.app_proteger_suceso_preventivo_centro()'::regprocedure, 'r', 1),
                ('public.app_proteger_presentes_paralizacion()'::regprocedure, 'r', 1),
                ('public.app_inbound_tce_coteja_salida(uuid,uuid,integer,boolean)'::regprocedure, 'u', 2)
            ) AS cambios(funcion, alias_fila, veces)
            LOOP
                original := pg_catalog.pg_get_functiondef(paso.funcion);
                anterior := 'FROM public."RegistrosAcceso" ' || paso.alias_fila;
                siguiente := pg_catalog.format(
                    $sql$FROM (SELECT m.* FROM public."RegistrosAcceso" m WHERE m."Tipo" <> 'Rectificacion'
                          AND NOT EXISTS (SELECT FROM public."RegistrosAcceso" cr
                                           WHERE cr."TenantId" = m."TenantId" AND cr."EntradaRectificadaId" = m."Id")) %I$sql$,
                    paso.alias_fila);
                IF {{(revertir ? "TRUE" : "FALSE")}} THEN
                    SELECT siguiente, anterior INTO anterior, siguiente;
                END IF;
                IF length(original) - length(replace(original, anterior, '')) <> paso.veces * length(anterior) THEN
                    RAISE EXCEPTION 'B037: definición de % inesperada.', paso.funcion;
                END IF;
                EXECUTE replace(original, anterior, siguiente);
            END LOOP;
        END;
        $b037$;

        DO $b037$
        DECLARE
            original text := pg_catalog.pg_get_functiondef('public.app_inbound_tec_ingresos(date,date)'::regprocedure);
            anterior text;
            siguiente text;
            paso record;
        BEGIN
            FOR paso IN SELECT * FROM (VALUES
                ($a$sa."Tipo" <> 'Entrada'$a$, $b$sa."Tipo" = 'Salida'$b$),
                ($a$e."Tipo" = 'Entrada'$a$, $b$e."Tipo" = 'Entrada' AND NOT EXISTS (SELECT FROM public."RegistrosAcceso" cr WHERE cr."TenantId" = e."TenantId" AND cr."EntradaRectificadaId" = e."Id")$b$),
                ($a$x."Tipo" = 'Entrada'$a$, $b$x."Tipo" = 'Entrada' AND NOT EXISTS (SELECT FROM public."RegistrosAcceso" cr WHERE cr."TenantId" = x."TenantId" AND cr."EntradaRectificadaId" = x."Id")$b$)
            ) AS cambios(antes, despues)
            LOOP
                anterior := paso.{{(revertir ? "despues" : "antes")}};
                siguiente := paso.{{(revertir ? "antes" : "despues")}};
                IF length(original) - length(replace(original, anterior, '')) <> length(anterior) THEN
                    RAISE EXCEPTION 'B037: definición de lectura inversa inesperada.';
                END IF;
                original := replace(original, anterior, siguiente);
            END LOOP;
            EXECUTE original;
        END;
        $b037$;
        """.ReplaceLineEndings("\n");
}
