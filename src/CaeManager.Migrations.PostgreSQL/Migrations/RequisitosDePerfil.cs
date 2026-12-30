using Microsoft.EntityFrameworkCore.Migrations.Operations;
using static CaeManager.Migrations.PostgreSQL.Migrations.LecturaInboundPorParticipacion;

namespace CaeManager.Migrations.PostgreSQL.Migrations;

internal static class RequisitosDePerfil
{
    // Se mantienen los filtros de participación, la edición de cada nivel al dar de alta el
    // contrato, las excepciones y los ajustes de X-2. La función anterior sigue disponible.
    internal static string Crear()
    {
        var sql = new RevisionRequisitoPorAltaTec().UpOperations.OfType<SqlOperation>().Last().Sql
            .ReplaceLineEndings("\n");
        sql = UnaSolaVez(sql, "CREATE OR REPLACE FUNCTION public.app_inbound_tec_requerimientos()",
            "CREATE FUNCTION public.app_inbound_tec_requerimientos_perfil()");
        const string fin = "\"ReingresoEnUtc\" timestamptz)";
        sql = UnaSolaVez(sql, fin, "\"ReingresoEnUtc\" timestamptz, \"AsignacionPerfilId\" uuid)");
        const string ultima = "(c.participacion).\"ReingresoEnUtc\")";
        var primera = sql.IndexOf(ultima, StringComparison.Ordinal);
        var segunda = sql.LastIndexOf(ultima, StringComparison.Ordinal);
        if (primera < 0 || primera == segunda)
            throw new InvalidOperationException("Se esperaban las dos ramas de requisitos del contrato.");
        sql = sql.Insert(segunda + ultima.Length, ", NULL::uuid")
            .Insert(primera + ultima.Length, ", perfil.asignacion");

        var inicio = sql.IndexOf("AND ((p.\"Tipo\" = 'DeCentro'", StringComparison.Ordinal);
        var final = sql.IndexOf("JOIN public.\"RequisitosPlantilla\" vigente", StringComparison.Ordinal);
        if (inicio < 0 || final <= inicio)
            throw new InvalidOperationException("No se pudo aislar el filtro de plantillas del contrato.");
        var comun = sql[(inicio + 4)..final].Trim();
        sql = sql[..inicio] + $$"""
            CROSS JOIN LATERAL (
                SELECT NULL::uuid AS asignacion WHERE {{comun}}
                UNION ALL
                SELECT ax."Id"
                  FROM public."AsignacionesTrabajadorContratoAcceso" ax
                  JOIN public."Trabajadores" tx ON tx."TenantId"=v_tec AND tx."Id"=ax."TrabajadorId"
                   AND NOT tx."EstaEliminado" AND tx."AnonimizadoEnUtc" IS NULL
                  JOIN LATERAL public.app_inbound_lectura_del_contrato(c."TenantId",c."Id",v_hoy) permiso
                    ON permiso.tenant_contratista=v_tec AND permiso.centro_id=c."CentroId"
                  JOIN LATERAL (
                      SELECT d.* FROM public."PerfilesTrabajador" d
                       WHERE d."TenantId"=v_tec AND d."TrabajadorId"=ax."TrabajadorId"
                         AND d."VigenteDesde"<=v_hoy
                       ORDER BY d."VigenteDesde" DESC LIMIT 1
                  ) declarado ON true
                  LEFT JOIN LATERAL (
                      SELECT k.* FROM public."CorreccionesPerfilTrabajador" k
                       WHERE k."TenantId"=c."TenantId" AND k."ContratoAccesoId"=c."Id"
                         AND k."TenantOrigenId"=v_tec AND k."TrabajadorOrigenId"=ax."TrabajadorId"
                         AND k."VigenteDesde"<=v_hoy
                       ORDER BY k."Revision" DESC LIMIT 1
                  ) corregido ON NOT corregido."Retirada"
                 WHERE ({{comun}}) IS NOT TRUE
                   AND ax."TenantId"=v_tec AND ax."TenantTceId"=c."TenantId"
                   AND ax."ContratoAccesoId"=c."Id" AND ax."CentroId"=c."CentroId"
                   AND ax."Estado"='Confirmada' AND ax."RetiradaEnUtc" IS NULL
                   AND CASE WHEN corregido."Id" IS NOT NULL THEN
                       (p."Tipo"='PorPuesto' AND p."PuestoId"=corregido."PuestoId")
                       OR (p."Tipo"='PorActividad' AND p."ActividadId"=ANY(corregido."ActividadIds"))
                       OR (p."Tipo"='PorRiesgo' AND p."RiesgoId"=ANY(corregido."RiesgoIds"))
                   ELSE
                       (p."Tipo"='PorPuesto' AND EXISTS (SELECT FROM public."CatalogoPuestos" cp
                            WHERE cp."Id"=p."PuestoId" AND cp."Codigo"=declarado."CodigoPuesto"))
                       OR (p."Tipo"='PorActividad' AND EXISTS (SELECT FROM public."CatalogoActividades" ca
                            WHERE ca."Id"=p."ActividadId" AND ca."Codigo"=ANY(declarado."CodigosActividades")))
                       OR (p."Tipo"='PorRiesgo' AND EXISTS (SELECT FROM public."CatalogoRiesgos" cr
                            WHERE cr."Id"=p."RiesgoId" AND cr."Codigo"=ANY(declarado."CodigosRiesgos")))
                   END
            ) perfil
            """ + "\n" + sql[final..];
        const string tipo = "JOIN public.\"TiposDocumento\" td ON td.\"TenantId\" = r.\"TenantId\"";
        sql = UnaSolaVez(sql, tipo, tipo + " AND (perfil.asignacion IS NULL OR r.\"Entidad\"='Trabajador')");
        return sql + """

            REVOKE ALL ON FUNCTION public.app_inbound_tec_requerimientos_perfil()
                FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tec_requerimientos_perfil() TO cae_app_runtime;
            """;
    }
}
