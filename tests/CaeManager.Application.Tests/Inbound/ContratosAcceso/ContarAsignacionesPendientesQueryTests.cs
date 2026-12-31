using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ContarAsignacionesPendientes;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Plataforma;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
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

    private Task<int?> ConsultarAsync(bool gestionar = true, bool ladoGestion = true, bool simular = false,
        SesionPrivilegiadaActiva? sesionRevalidada = null)
    {
        var actor = ActorAuditoria.Normal(Guid.NewGuid()) with { UsuarioSimuladoId = simular ? Guid.NewGuid() : null };
        var handler = new ContarAsignacionesPendientesQueryHandler(_contratos,
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteEmpresarial],
                centroIdsVisibles: [_centro], ladoDeGestion: ladoGestion),
            new CapacidadFalsa(gestionar), new TenantActualFijo(_tce), new SesionDePrueba(sesionRevalidada), new ActorFijo(actor), _contador);
        return handler.Handle(new ContarAsignacionesPendientesQuery(), CancellationToken.None);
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

    internal static RecuentoAsignacionesPagina RecuentoParaPruebas() =>
        new(new TenantActualFijo(Guid.NewGuid()), new SesionDePrueba(null),
            new ActorFijo(ActorAuditoria.Normal(Guid.NewGuid())), new ContadorFalso(),
            NullLogger<RecuentoAsignacionesPagina>.Instance);

    private ObtenerContratosAccesoQueryHandler Listado(bool gestionar = true, bool ladoGestion = true,
        bool simular = false, SesionPrivilegiadaActiva? sesion = null)
    {
        var actor = ActorAuditoria.Normal(Guid.NewGuid()) with { UsuarioSimuladoId = simular ? Guid.NewGuid() : null };
        var recuento = new RecuentoAsignacionesPagina(new TenantActualFijo(_tce), new SesionDePrueba(sesion),
            new ActorFijo(actor), _contador, NullLogger<RecuentoAsignacionesPagina>.Instance);
        return new(_contratos, new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: [_clienteEmpresarial], centroIdsVisibles: [_centro], ladoDeGestion: ladoGestion),
            new PoliticaNotaInternaFalsa(false), new CapacidadFalsa(gestionar), recuento);
    }

    [Fact]
    public async Task El_indice_el_listado_sin_pagina_y_la_pagina_sin_contratos_visibles_no_piden_recuentos()
    {
        var id = Crear();
        var listado = Listado();

        (await listado.Handle(new() { SoloIndice = true, IdsPagina = [id] }, default))
            .Should().ContainSingle().Which.AsignacionesPorDecidir.Should().BeNull();
        (await listado.Handle(new(), default)).Should().ContainSingle().Which.AsignacionesPorDecidir.Should().BeNull();
        (await listado.Handle(new() { IdsPagina = [Guid.NewGuid()] }, default)).Should().BeEmpty();
        _contador.Consultas.Should().BeEmpty();
    }

    [Fact]
    public async Task El_aviso_se_calcula_en_lote_solo_para_la_pagina_y_los_contratos_autorizados()
    {
        var uno = Crear();
        var dos = Crear();
        Crear(); // Otra página.
        var otroCentro = Crear(centro: Guid.NewGuid());
        var otroCliente = Crear(clienteEmpresarial: Guid.NewGuid());
        var otroTenant = Crear(tenant: Guid.NewGuid());
        var listado = Listado();
        var indice = await listado.Handle(new() { SoloIndice = true }, default);
        indice.Should().NotBeEmpty().And.OnlyContain(f => f.AsignacionesPorDecidir == null);
        _contador.Consultas.Should().BeEmpty();

        var filas = await listado.Handle(new() { IdsPagina = [uno, dos, otroCentro, otroCliente, otroTenant] }, default);

        _contador.Consultas.Should().ContainSingle().Which.Should().BeEquivalentTo([uno, dos]);
        filas.Where(f => f.AsignacionesPorDecidir == 2).Select(f => f.Id).Should().BeEquivalentTo([uno, dos]);
        filas.Should().NotContain(f => f.Id != uno && f.Id != dos && f.AsignacionesPorDecidir != null);
    }

    [Theory]
    [InlineData(false, true, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, true, false)]
    [InlineData(true, true, false, true)]
    public async Task Leer_la_lista_no_basta_para_recibir_la_cifra(bool gestionar, bool ladoGestion, bool simular, bool privilegiada)
    {
        var id = Crear();
        var listado = Listado(gestionar, ladoGestion, simular, privilegiada
            ? new SesionPrivilegiadaActiva(Guid.NewGuid(), Guid.NewGuid(), _tce, CapacidadPrivilegio.SoporteLectura, null)
            : null);

        var filas = await listado.Handle(new() { IdsPagina = [id] }, default);

        filas.Single().AsignacionesPorDecidir.Should().BeNull();
        _contador.Consultas.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_falla_el_recuento_se_conserva_la_pagina_sin_cifra()
    {
        var id = Crear();
        _contador.Falla = true;

        var filas = await Listado().Handle(new() { IdsPagina = [id] }, default);

        _contador.Consultas.Should().ContainSingle();
        filas.Single().AsignacionesPorDecidir.Should().BeNull();
    }

    private sealed class ContadorFalso : IContadorAsignacionesPendientesTce
    {
        public List<Guid[]> Consultas { get; } = [];
        public bool Falla { get; set; }

        public Task<IReadOnlyDictionary<Guid, int>> ContarPorContratoAsync(
            IQueryable<Guid> contratosVisibles, CancellationToken cancellationToken)
        {
            var ids = contratosVisibles.ToArray();
            Consultas.Add(ids);
            if (Falla)
                throw new InvalidOperationException("Recuento no disponible");
            return Task.FromResult<IReadOnlyDictionary<Guid, int>>(ids.ToDictionary(id => id, _ => 2));
        }

        public Task<int> ContarAsync(IQueryable<Guid> contratosVisibles, CancellationToken cancellationToken)
        {
            Consultas.Add(contratosVisibles.ToArray());
            return Task.FromResult(7);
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
