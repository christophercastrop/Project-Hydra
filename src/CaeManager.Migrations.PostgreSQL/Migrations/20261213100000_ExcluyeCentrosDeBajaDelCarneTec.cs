using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CaeManager.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// El carné del Tenant TEC solo ofrece Centros de Trabajo sin baja lógica, aunque el contrato siga vigente.
    /// El Trabajador con una entrada abierta puede salir con el QR que ya tenía. La portería del Tenant TCE
    /// comprueba ese token y la entrada abierta sin volver a consultar el carné del Tenant TEC. Límite: si ya no conserva
    /// ese QR, o su clave de firma se retiró, el carné nuevo no cubre el Centro y la entrada queda abierta hasta que exista
    /// la salida manual. Es el mismo límite que al finalizar el último contrato que habilita ese Centro.
    /// </summary>
    public partial class ExcluyeCentrosDeBajaDelCarneTec : Migration
    {
        private const string UnionCentro =
            """
            JOIN public."Centros" ce ON ce."TenantId" = c."TenantId" AND ce."Id" = c."CentroId"
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            var anterior = AlineaCierreRealLecturasInboundConAptitud.CredencialesAlineada;
            var indice = anterior.IndexOf(UnionCentro, StringComparison.Ordinal);
            if (indice < 0 || indice != anterior.LastIndexOf(UnionCentro, StringComparison.Ordinal))
                throw new InvalidOperationException("Se esperaba una única unión con el Centro de Trabajo en el carné del Tenant TEC.");

            migrationBuilder.Sql(anterior.Insert(indice + UnionCentro.Length, " AND NOT ce.\"EstaEliminado\""));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(AlineaCierreRealLecturasInboundConAptitud.CredencialesAlineada);
        }
    }
}
