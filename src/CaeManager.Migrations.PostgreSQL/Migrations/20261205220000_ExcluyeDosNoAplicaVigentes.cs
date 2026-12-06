using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// B-16 (Q12 y Q13): la base impide dos «No aplica» que valgan a la vez sobre el mismo contrato de acceso, el mismo requisito
    /// y el mismo sujeto, también cuando los crean dos peticiones simultáneas que pasan las dos la comprobación del Command. La
    /// restricción de exclusión <c>EX_ExcepcionesRequisito_UnNoAplicaVigente</c> sigue el patrón de
    /// <see cref="AnadeEsquemaRequisitosB15"/>: igualdad de Tenant, contrato y requisito, igualdad de sujeto y solape del periodo
    /// <c>[VigenteDesde, VigenteHasta]</c>, con fin inclusivo y sin fin como abierto (el retirado hoy vale hasta mañana, Q11).
    /// <para>
    /// <b>Sujeto.</b> La clave de <c>ReglaNoAplicaRequisito.HayDuplicadoActivo</c>: un sujeto nulo es todo el contrato, y uno de
    /// todo el contrato no choca con uno de un Trabajador o de un vehículo o máquina concreto. El nulo se compara como el uuid
    /// cero, que nunca es un sujeto (el dominio y el validador lo rechazan). La clase del sujeto no hace falta: la fija la entidad
    /// del requisito, y el requisito ya está en la clave.
    /// </para>
    /// <para>
    /// <b>Eliminados.</b> No cuentan, como en el Command, que lee con el filtro global de borrado lógico.
    /// </para>
    /// <para>
    /// <b>Datos existentes.</b> No se corrige ni se borra ninguna fila: si ya hay dos que se solapan, la migración falla con un
    /// mensaje que nombra la tabla. La comprobación previa solo ve lo que la RLS deja ver al rol que migra; el bloque que crea la
    /// restricción traduce además su propio 23P01, que no depende de la RLS, al mismo mensaje.
    /// </para>
    /// <para>
    /// Sin cambio de modelo de EF (la restricción no se modela, como las de B15), sin GRANT nuevos y sin tocar la RLS.
    /// <b>Ranura anterior.</b> Compatible mientras drena: escribe con la misma regla que el Command, y el choque que ahora
    /// responde la base lo responde su guardado como un error de guardado. <b>Down</b>: retira la restricción.
    /// </para>
    /// </summary>
    public partial class ExcluyeDosNoAplicaVigentes : Migration
    {
        /// <summary>El Up: comprobación previa y la restricción de exclusión.</summary>
        public const string ExcluyeSolapes =
            """
            DO $$
            BEGIN
                IF EXISTS (
                    SELECT 1
                      FROM public."ExcepcionesRequisito" a
                      JOIN public."ExcepcionesRequisito" b
                        ON a."TenantId" = b."TenantId"
                       AND a."ContratoAccesoId" = b."ContratoAccesoId"
                       AND a."RequisitoId" = b."RequisitoId"
                       AND a."SujetoId" IS NOT DISTINCT FROM b."SujetoId"
                       AND a."Id" < b."Id"
                     WHERE NOT a."EstaEliminado" AND NOT b."EstaEliminado"
                       AND daterange(a."VigenteDesde", a."VigenteHasta", '[]') && daterange(b."VigenteDesde", b."VigenteHasta", '[]')) THEN
                    RAISE EXCEPTION 'ExcepcionesRequisito tiene dos «No aplica» que se solapan sobre el mismo contrato de acceso, requisito y sujeto. Resuélvelos antes de aplicar ExcluyeDosNoAplicaVigentes.';
                END IF;
                BEGIN
                    ALTER TABLE public."ExcepcionesRequisito"
                        ADD CONSTRAINT "EX_ExcepcionesRequisito_UnNoAplicaVigente"
                        EXCLUDE USING gist ("TenantId" WITH =, "ContratoAccesoId" WITH =, "RequisitoId" WITH =,
                                            (COALESCE("SujetoId", '00000000-0000-0000-0000-000000000000'::uuid)) WITH =,
                                            daterange("VigenteDesde", "VigenteHasta", '[]') WITH &&)
                        WHERE (NOT "EstaEliminado");
                EXCEPTION WHEN exclusion_violation THEN
                    RAISE EXCEPTION 'ExcepcionesRequisito tiene dos «No aplica» que se solapan sobre el mismo contrato de acceso, requisito y sujeto. Resuélvelos antes de aplicar ExcluyeDosNoAplicaVigentes.';
                END;
            END
            $$;
            """;

        /// <summary>El Down: sin la restricción, como lo dejó <see cref="AnadeEsquemaRequisitosOla1"/>.</summary>
        public const string RetiraExclusion =
            """
            ALTER TABLE public."ExcepcionesRequisito" DROP CONSTRAINT "EX_ExcepcionesRequisito_UnNoAplicaVigente";
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ExcluyeSolapes);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RetiraExclusion);
        }
    }
}
