using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerAutorizacionesLectura;
using CaeManager.Domain.Inbound.AutorizacionesLectura;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AutorizacionesLectura;

/// <summary>Consulta de las autorizaciones de lectura del modelo anterior por contrato de acceso.</summary>
public class AutorizacionLecturaHandlersTests
{
    private const string Administrador = "Administrador";
    private static readonly DateOnly Desde = new(2026, 3, 1);

    private readonly Guid _tenantDestinatario = Guid.NewGuid();
    private readonly Guid _contrato = Guid.NewGuid();
    private readonly AutorizacionLecturaRepositorioFalso _repositorio = new();

    public static TheoryData<string?> RolesSinLectura => ["GestorCae", "CoordinadorCae", "Consulta", "DireccionCae", null];

    private static CurrentUserServiceFalso Usuario(string? rol) => new(Guid.NewGuid(), rol, Guid.NewGuid());

    private AutorizacionLecturaDocumental Existente(bool revocada = false, params Guid[] trabajadorIds)
    {
        var autorizacion = AutorizacionLecturaDocumental.Conceder(
            _tenantDestinatario, _contrato, false, Desde, null, Guid.NewGuid(), DateTime.UtcNow);
        _repositorio.Agregar(autorizacion);
        foreach (var id in trabajadorIds)
            _repositorio.AgregarTrabajador(autorizacion.AsignarTrabajador(id));
        if (revocada)
            autorizacion.Revocar(Guid.NewGuid(), DateTime.UtcNow);
        return autorizacion;
    }

    [Theory]
    [MemberData(nameof(RolesSinLectura))]
    public async Task La_consulta_es_solo_del_Administrador(string? rol)
    {
        Existente(trabajadorIds: [Guid.NewGuid()]);

        var lista = await new ObtenerAutorizacionesLecturaQueryHandler(new AutorizacionesLecturaQueryContextFalso(_repositorio), Usuario(rol), new AutorizacionInboundQuePermite())
            .Handle(new ObtenerAutorizacionesLecturaQuery(), CancellationToken.None);

        lista.Should().BeEmpty();
    }

    [Fact]
    public async Task La_consulta_del_Administrador_cuenta_Trabajadores_y_da_el_estado()
    {
        var vigente = Existente(trabajadorIds: [Guid.NewGuid(), Guid.NewGuid()]);
        var revocada = Existente(revocada: true);

        var lista = await new ObtenerAutorizacionesLecturaQueryHandler(new AutorizacionesLecturaQueryContextFalso(_repositorio), Usuario(Administrador), new AutorizacionInboundQuePermite())
            .Handle(new ObtenerAutorizacionesLecturaQuery(), CancellationToken.None);

        lista.Should().HaveCount(2);
        lista.Single(a => a.Id == vigente.Id).NumeroTrabajadores.Should().Be(2);
        lista.Single(a => a.Id == vigente.Id).Estado.Should().Be(EstadoAutorizacionLectura.Vigente);
        lista.Single(a => a.Id == revocada.Id).Estado.Should().Be(EstadoAutorizacionLectura.Revocada);
        lista.Single(a => a.Id == revocada.Id).NumeroTrabajadores.Should().Be(0);
    }
}
