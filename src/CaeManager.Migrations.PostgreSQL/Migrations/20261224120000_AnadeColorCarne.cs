using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Color del carné por Tenant TCE. <c>PlantillasCredencial.Color</c> lleva valor por omisión, así que es compatible con la
    /// ranura anterior, y un CHECK con los seis colores. <c>app_inbound_tec_colores_carne()</c> da al Tenant TEC el color de sus
    /// credenciales en vigor y nada más de la plantilla: se apoya en <c>app_inbound_tec_credenciales()</c>, que exige el contexto
    /// firmado (42501), pone el Tenant TEC desde él y aplica el gate D10. Una credencial ajena, revocada o de un Tenant TCE sin
    /// plantilla se omite, sin distinguir el caso. Tiene el mismo propietario que la función en la que se apoya.
    /// </summary>
    public partial class AnadeColorCarne : Migration
    {
        public const string CreaFuncionColoresCarne =
            """
            CREATE FUNCTION public.app_inbound_tec_colores_carne()
                RETURNS TABLE("CredencialId" uuid, "Color" text)
                LANGUAGE sql VOLATILE SECURITY DEFINER
                SET search_path TO 'pg_catalog', 'pg_temp'
                AS $$
                SELECT DISTINCT f."CredencialId", p."Color"::text
                  FROM public.app_inbound_tec_credenciales() f
                  JOIN public."PlantillasCredencial" p ON p."TenantId" = f."TenantTceId" AND NOT p."EstaEliminado"
                 WHERE f."Disponible";
            $$;
            REVOKE ALL ON FUNCTION public.app_inbound_tec_colores_carne() FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;
            GRANT EXECUTE ON FUNCTION public.app_inbound_tec_colores_carne() TO cae_app_runtime;
            DO $propiedad$
            DECLARE
                v_propietario name;
            BEGIN
                SELECT pg_catalog.pg_get_userbyid(p.proowner) INTO STRICT v_propietario
                  FROM pg_catalog.pg_proc p
                 WHERE p.oid = 'public.app_inbound_tec_credenciales()'::regprocedure;
                EXECUTE pg_catalog.format('ALTER FUNCTION public.app_inbound_tec_colores_carne() OWNER TO %I', v_propietario);
            END;
            $propiedad$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Color",
                table: "PlantillasCredencial",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "Azul");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PlantillasCredencial_ColorPermitido",
                table: "PlantillasCredencial",
                sql: "\"Color\" IN ('Azul', 'Petroleo', 'Ciruela', 'Pizarra', 'Vino', 'Cafe')");

            // El runtime actualiza la plantilla por columnas (AnadePlantillasCredencial): sin este permiso no cambiaría el color.
            migrationBuilder.Sql("""GRANT UPDATE ("Color") ON TABLE public."PlantillasCredencial" TO cae_app_runtime;""");
            migrationBuilder.Sql(CreaFuncionColoresCarne);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS public.app_inbound_tec_colores_carne();");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PlantillasCredencial_ColorPermitido",
                table: "PlantillasCredencial");

            migrationBuilder.DropColumn(
                name: "Color",
                table: "PlantillasCredencial");
        }
    }
}
