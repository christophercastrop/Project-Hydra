using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ContarAsignacionesPendientes;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Plataforma;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public class ContarAsignacionesPendientesQueryTests
{
    private readonly Guid _tce = Guid.NewGuid();
    private readonly Guid _clienteEmpresarial = Guid.NewGuid();
    private readonly Guid _centro = Guid.NewGuid();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly ContadorFalso _contador = new();

    private Guid Crear(Guid? tenant = null, Guid? clienteEmpresarial = null, Guid? centro = null)
    {
        var contrato = ContratoAcceso.Crear(clienteEmpresarial ?? _clienteEmpresarial, centro ?? _centro,
            Guid.NewGuid(), DiaDeNegocio.Hoy().AddDays(-1), null, null);
        contrato.VincularTenantContratista(Guid.NewGuid());
        _contratos.ListaContratos.Add(TenantDeEntidad.Fijar(contrato, tenant ?? _tce));
        return contrato.Id;
    }

    private AlcanceDatosServiceFalso Alcance(bool ladoGestion) =>
        new(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteEmpresarial], centroIdsVisibles: [_centro],
            ladoDeGestion: ladoGestion);

    private static ActorFijo Actor(bool simular) =>
        new(ActorAuditoria.Normal(Guid.NewGuid()) with { UsuarioSimuladoId = simular ? Guid.NewGuid() : null });

    private Task<int?> ConsultarAsync(bool gestionar = true, bool ladoGestion = true, bool simular = false,
        SesionPrivilegiadaActiva? sesionRevalidada = null)
    {
        var handler = new ContarAsignacionesPendientesQueryHandler(_contratos, Alcance(ladoGestion),
            new CapacidadFalsa(gestionar), new TenantActualFijo(_tce), new SesionDePrueba(sesionRevalidada), Actor(simular), _contador);
        return handler.Handle(new ContarAsignacionesPendientesQuery(), CancellationToken.None);
    }

    private Task<IReadOnlyDictionary<Guid, int>?> ConsultarPorContratoAsync(bool gestionar = true, bool ladoGestion = true,
        bool simular = false, SesionPrivilegiadaActiva? sesionRevalidada = null)
    {
        var handler = new ContarAsignacionesPendientesPorContratoQueryHandler(_contratos, Alcance(ladoGestion),
            new CapacidadFalsa(gestionar), new TenantActualFijo(_tce), new SesionDePrueba(sesionRevalidada), Actor(simular), _contador);
        return handler.Handle(new ContarAsignacionesPendientesPorContratoQuery(), CancellationToken.None);
    }

    [Fact]
    public async Task Solo_entrega_al_recuento_los_contratos_del_Tenant_y_de_la_cartera_con_Centro_visible()
    {
        var primero = Crear();
        Crear(tenant: Guid.NewGuid());
        Crear(clienteEmpresarial: Guid.NewGuid());
        Crear(centro: Guid.NewGuid());
        var segundo = Crear();

        (await ConsultarAsync()).Should().Be(7);
        _contador.Consultas.Should().ContainSingle().Which.Should().BeEquivalentTo([primero, segundo]);
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task Sin_gestion_desde_el_portal_o_en_impersonacion_no_consulta(bool gestionar, bool ladoGestion, bool simular)
    {
        Crear();

        (await ConsultarAsync(gestionar, ladoGestion, simular)).Should().BeNull();
        _contador.Consultas.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_al_revalidar_hay_Sesion_Privilegiada_sin_impersonacion_no_consulta()
    {
        Crear();
        var sesion = new SesionPrivilegiadaActiva(Guid.NewGuid(), Guid.NewGuid(), _tce,
            CapacidadPrivilegio.SoporteLectura, null);

        (await ConsultarAsync(sesionRevalidada: sesion)).Should().BeNull();
        _contador.Consultas.Should().BeEmpty();
    }

    [Fact]
    public async Task El_reparto_por_contrato_deja_fuera_otro_Tenant_el_contrato_fuera_de_cartera_y_el_Centro_no_visible()
    {
        var propio = Crear();
        var deOtroTenant = Crear(tenant: Guid.NewGuid());
        var fueraDeCartera = Crear(clienteEmpresarial: Guid.NewGuid());
        var deCentroNoVisible = Crear(centro: Guid.NewGuid());

        var reparto = await ConsultarPorContratoAsync();

        reparto.Should().ContainKey(propio).And.NotContainKey(deOtroTenant)
            .And.NotContainKey(fueraDeCartera).And.NotContainKey(deCentroNoVisible);
        _contador.Consultas.Should().ContainSingle("una sola consulta para todos").Which.Should().Equal(propio);
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task El_reparto_sin_capacidad_fuera_del_lado_de_gestion_o_en_impersonacion_no_consulta(
        bool gestionar, bool ladoGestion, bool simular)
    {
        Crear();

        (await ConsultarPorContratoAsync(gestionar, ladoGestion, simular)).Should().BeNull();
        _contador.Consultas.Should().BeEmpty();
    }

    [Fact]
    public async Task El_reparto_con_Sesion_Privilegiada_al_revalidar_no_consulta()
    {
        Crear();
        var sesion = new SesionPrivilegiadaActiva(Guid.NewGuid(), Guid.NewGuid(), _tce,
            CapacidadPrivilegio.SoporteLectura, null);

        (await ConsultarPorContratoAsync(sesionRevalidada: sesion)).Should().BeNull();
        _contador.Consultas.Should().BeEmpty();
    }

    private sealed class ContadorFalso : IContadorAsignacionesPendientesTce
    {
        public List<Guid[]> Consultas { get; } = [];

        public Task<int> ContarAsync(IQueryable<Guid> contratosVisibles, CancellationToken cancellationToken)
        {
            Consultas.Add(contratosVisibles.ToArray());
            return Task.FromResult(7);
        }

        public Task<IReadOnlyDictionary<Guid, int>> ContarPorContratoAsync(
            IQueryable<Guid> contratosVisibles, CancellationToken cancellationToken)
        {
            var ids = contratosVisibles.ToArray();
            Consultas.Add(ids);
            return Task.FromResult<IReadOnlyDictionary<Guid, int>>(ids.ToDictionary(id => id, _ => 7));
        }
    }

    private sealed class CapacidadFalsa(bool gestionar) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(capacidad == CapacidadInbound.LeerInbound || (gestionar && capacidad == CapacidadInbound.GestionarInbound));
    }

    private sealed class SesionDePrueba(SesionPrivilegiadaActiva? revalidada) : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(revalidada);
    }

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }
}
