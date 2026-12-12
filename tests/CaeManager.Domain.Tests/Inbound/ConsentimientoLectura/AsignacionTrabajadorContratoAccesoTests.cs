using CaeManager.Domain.Inbound.ConsentimientoLectura;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.ConsentimientoLectura;

public class AsignacionTrabajadorContratoAccesoTests
{
    private static readonly DateTime Ahora = new(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc);
    private static readonly Guid TenantTce = Guid.NewGuid();
    private static readonly Guid Contrato = Guid.NewGuid();
    private static readonly Guid Centro = Guid.NewGuid();
    private static readonly Guid Trabajador = Guid.NewGuid();

    private static AsignacionTrabajadorContratoAcceso Nueva(Guid? usuario = null) =>
        AsignacionTrabajadorContratoAcceso.Asignar(TenantTce, Contrato, Centro, Trabajador, usuario ?? Guid.NewGuid(), Ahora);

    [Fact]
    public void Asignar_conserva_el_contrato_el_Centro_el_Trabajador_quien_y_cuando_y_nace_vigente()
    {
        var usuario = Guid.NewGuid();

        var asignacion = Nueva(usuario);

        (asignacion.TenantTceId, asignacion.ContratoAccesoId, asignacion.CentroId, asignacion.TrabajadorId)
            .Should().Be((TenantTce, Contrato, Centro, Trabajador));
        asignacion.AsignadaPorUsuarioId.Should().Be(usuario);
        asignacion.AsignadaEnUtc.Should().Be(Ahora);
        asignacion.EstaVigente.Should().BeTrue();
        asignacion.RetiradaEnUtc.Should().BeNull();
        asignacion.RetiradaPorUsuarioId.Should().BeNull();
        asignacion.Estado.Should().Be(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar,
            "nace pendiente: la confirma o la rechaza el Tenant TCE, no el Tenant TEC que asigna");
        asignacion.DecididaEnUtc.Should().BeNull();
        typeof(AsignacionTrabajadorContratoAcceso).GetProperty(nameof(AsignacionTrabajadorContratoAcceso.Estado))!
            .SetMethod!.IsPublic.Should().BeFalse("nadie fuera de la entidad cambia el estado");
    }

    [Theory]
    [InlineData("tenantTceId")]
    [InlineData("contratoAccesoId")]
    [InlineData("centroId")]
    [InlineData("trabajadorId")]
    [InlineData("asignadaPorUsuarioId")]
    public void Asignar_exige_cada_coordenada_y_el_autor(string vacio)
    {
        Guid Valor(string nombre) => nombre == vacio ? Guid.Empty : Guid.NewGuid();

        FluentActions.Invoking(() => AsignacionTrabajadorContratoAcceso.Asignar(
                Valor("tenantTceId"), Valor("contratoAccesoId"), Valor("centroId"), Valor("trabajadorId"),
                Valor("asignadaPorUsuarioId"), Ahora))
            .Should().Throw<ArgumentException>().WithParameterName(vacio);
    }

    [Theory]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    public void Asignar_y_retirar_exigen_UTC_sin_dejar_una_retirada_parcial(DateTimeKind tipo)
    {
        var usuario = Guid.NewGuid();
        var instante = DateTime.SpecifyKind(Ahora.AddHours(1), tipo);
        var asignar = () => AsignacionTrabajadorContratoAcceso.Asignar(
            TenantTce, Contrato, Centro, Trabajador, usuario, instante);
        asignar.Should().Throw<ArgumentException>().WithParameterName("ahoraUtc");

        var asignacion = Nueva();
        var retirar = () => asignacion.Retirar(usuario, instante);
        retirar.Should().Throw<ArgumentException>().WithParameterName("ahoraUtc");
        asignacion.RetiradaEnUtc.Should().BeNull();
        asignacion.RetiradaPorUsuarioId.Should().BeNull();
    }

    [Fact]
    public void Retirar_es_una_sola_vez_con_autor_y_no_antes_de_la_asignacion()
    {
        var asignacion = Nueva();
        var usuario = Guid.NewGuid();

        FluentActions.Invoking(() => asignacion.Retirar(Guid.Empty, Ahora)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => asignacion.Retirar(usuario, Ahora.AddSeconds(-1))).Should().Throw<ArgumentException>();
        asignacion.EstaVigente.Should().BeTrue("un intento fallido no deja nada a medias");

        asignacion.Retirar(usuario, Ahora.AddDays(1));

        asignacion.EstaVigente.Should().BeFalse();
        asignacion.RetiradaPorUsuarioId.Should().Be(usuario);
        asignacion.RetiradaEnUtc.Should().Be(Ahora.AddDays(1));
        FluentActions.Invoking(() => asignacion.Retirar(usuario, Ahora.AddDays(2)))
            .Should().Throw<InvalidOperationException>("la retirada es definitiva: volver a asignar es otra fila");
    }

    [Fact]
    public void Retirar_en_el_mismo_instante_de_la_asignacion_vale()
    {
        var asignacion = Nueva();

        asignacion.Retirar(Guid.NewGuid(), Ahora);

        asignacion.EstaVigente.Should().BeFalse();
    }
}
