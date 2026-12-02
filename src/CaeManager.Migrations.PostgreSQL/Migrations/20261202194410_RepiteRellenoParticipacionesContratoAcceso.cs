using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// IN-44, parte 2a: repite el relleno de <c>AnadeParticipacionesContratoAcceso</c> antes de que los lectores de Application
    /// lleguen a la Empresa contratista por <c>ParticipacionesContratoAcceso</c> (<c>AlcanceEmpresasContratistas</c>,
    /// <c>ObtenerContratosAccesoQuery</c>, <c>ContratoAccesoDto</c>). Durante el relevo azul/verde que despliega la parte 1, la
    /// ranura anterior, que no conoce la tabla, sigue dando de alta contratos sin participación; sin este relleno, la Empresa
    /// contratista de esos contratos dejaría de ser elegible para quien trabaja en el papel Inbound. Solo datos: no cambia el
    /// modelo, el Designer ni el snapshot.
    /// Orden de despliegue: solo cierra el hueco si la parte 1 ya está desplegada y la ranura anterior a ella retirada, porque
    /// desde entonces el dominio crea la participación en el alta. Si la parte 1 y esta salen en el mismo despliegue, la ranura
    /// previa a la parte 1 sigue dando de alta contratos sin participación después de los dos rellenos.
    /// </summary>
    public partial class RepiteRellenoParticipacionesContratoAcceso : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Mismo SQL que el relleno de la parte 1, que es idempotente (NOT EXISTS): solo crea la participación de los
            // contratos que no tienen ninguna. Son filas de todos los Tenants bajo FORCE ROW LEVEL SECURITY.
            // SECURITY: sin la guarda, un migrador que no salte la RLS no vería ninguna y la migración pasaría sin relleno.
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
                        RAISE EXCEPTION 'RepiteRellenoParticipacionesContratoAcceso necesita un migrador superusuario o con BYPASSRLS';
                    END IF;
                END
                $$;

                INSERT INTO public."ParticipacionesContratoAcceso"
                    ("Id", "TenantId", "ContratoAccesoId", "ClienteEmpresarialId", "EmpresaContratistaId", "Estado", "FechaAlta",
                     "Version", "CreadoEnUtc", "EstaEliminado")
                SELECT uuidv7(), c."TenantId", c."Id", c."ClienteEmpresarialId", c."EmpresaContratistaId", 'Activa',
                       c."FechaInicio", uuidv7(), c."CreadoEnUtc", false
                  FROM public."ContratosAcceso" c
                 WHERE NOT EXISTS (
                       SELECT 1 FROM public."ParticipacionesContratoAcceso" p
                        WHERE p."TenantId" = c."TenantId" AND p."ContratoAccesoId" = c."Id");
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Sin vuelta atrás: las filas rellenadas no se distinguen de las que creó el dominio, y la parte 1 ya las admite.
        }
    }
}
