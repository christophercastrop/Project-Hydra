using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// B-22, PR 2: escritura de <c>cae_app_runtime</c> sobre <c>VeredictosInbound</c>, ahora que tiene consumidor
    /// (<c>RegistrarVeredictoInboundCommand</c>, <c>DeshacerVeredictoInboundCommand</c> y la materialización de
    /// <c>RegistrarEvidenciaInboundCommand</c>, los tres con comprobación de cartera). <c>INSERT</c> de la fila y <c>UPDATE</c>
    /// solo de las columnas de la transición; ese <c>UPDATE</c> por columnas es también el que permite el <c>FOR UPDATE</c> de
    /// la materialización. Nunca <c>DELETE</c>, ni nada para Soporte TALVEG o el aprovisionamiento: un veredicto deshecho se
    /// conserva como hecho (<see cref="AnadeVeredictosInbound"/>). Las reglas de cada transición siguen en el disparador
    /// <c>TR_VeredictosInbound_SoloAvanza</c>, que esta migración no toca. Sin cambios de modelo.
    /// </summary>
    public partial class ConcedeEscrituraVeredictosInbound : Migration
    {
        public const string Concede =
            """
            GRANT INSERT ON TABLE public."VeredictosInbound" TO cae_app_runtime;
            GRANT UPDATE ("Estado", "DeshechoEnUtc", "MaterializadoEnUtc", "DescartadoEnUtc", "EvidenciaId") ON TABLE public."VeredictosInbound" TO cae_app_runtime;
            """;

        public const string Retira =
            """
            REVOKE UPDATE ("Estado", "DeshechoEnUtc", "MaterializadoEnUtc", "DescartadoEnUtc", "EvidenciaId") ON TABLE public."VeredictosInbound" FROM cae_app_runtime;
            REVOKE INSERT ON TABLE public."VeredictosInbound" FROM cae_app_runtime;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(Concede);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(Retira);
        }
    }
}
