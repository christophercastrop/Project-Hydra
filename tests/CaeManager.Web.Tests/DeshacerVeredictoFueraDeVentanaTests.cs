using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// B-22: <see cref="VeredictoInboundErrores.EsFueraDeVentana"/> lee el nombre de la restricción de <c>Exception.Data</c>,
/// porque Application no depende de Npgsql. Aquí, con la excepción real del proveedor, se fija que Npgsql deja ahí
/// <see cref="PostgresException.ConstraintName"/> con esa clave: si dejara de hacerlo, Deshacer dejaría de traducir el plazo
/// pasado y nada más lo diría fuera de CI. Lo que lanza de verdad el disparador lo prueba VeredictosInboundBajoRuntimeTests.
/// </summary>
public class DeshacerVeredictoFueraDeVentanaTests
{
    private static DbUpdateException Rechazo(string sqlState, string? restriccion) =>
        new("rechazado por la base", new PostgresException("rechazado", "ERROR", "ERROR", sqlState, constraintName: restriccion));

    [Fact]
    public void Npgsql_deja_el_nombre_de_la_restriccion_en_Data_con_la_clave_que_lee_Application()
    {
        var error = new PostgresException("rechazado", "ERROR", "ERROR", PostgresErrorCodes.CheckViolation,
            constraintName: "TR_VeredictosInbound_PlazoDeshacer");

        error.Data[VeredictoInboundErrores.ClaveRestriccion].Should().Be("TR_VeredictosInbound_PlazoDeshacer");
    }

    [Theory]
    [InlineData("TR_VeredictosInbound_PlazoDeshacer")]
    [InlineData("TR_VeredictosInbound_Terminal")]
    public void El_plazo_y_el_estado_terminal_del_disparador_son_fuera_de_ventana(string restriccion) =>
        VeredictoInboundErrores.EsFueraDeVentana(Rechazo(PostgresErrorCodes.CheckViolation, restriccion)).Should().BeTrue();

    [Theory]
    [InlineData(PostgresErrorCodes.CheckViolation, "TR_VeredictosInbound_HoraDeshacer")]
    [InlineData(PostgresErrorCodes.CheckViolation, "TR_VeredictosInbound_Congelado")]
    [InlineData(PostgresErrorCodes.CheckViolation, "CK_VeredictosInbound_EstadoCoherente")]
    [InlineData(PostgresErrorCodes.CheckViolation, null)]
    [InlineData(PostgresErrorCodes.InsufficientPrivilege, "TR_VeredictosInbound_Autor")]
    [InlineData(PostgresErrorCodes.InsufficientPrivilege, "TR_VeredictosInbound_PlazoDeshacer")]
    public void Cualquier_otro_rechazo_de_la_base_no_es_fuera_de_ventana(string sqlState, string? restriccion) =>
        VeredictoInboundErrores.EsFueraDeVentana(Rechazo(sqlState, restriccion)).Should().BeFalse();
}
