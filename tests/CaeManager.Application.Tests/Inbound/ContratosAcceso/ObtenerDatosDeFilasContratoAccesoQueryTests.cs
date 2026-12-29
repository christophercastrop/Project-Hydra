using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public class ObtenerDatosDeFilasContratoAccesoQueryTests
{
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly Empresa _clienteEmpresarial = Empresa.CrearComoContraparte("Logística Delta Sur S.A.", "B10380228");
    private readonly Empresa _empresaContratista = Empresa.CrearComoContraparte("Montajes Moncayo S.L.", "B10380236");
    private readonly Empresa _empresaQueTrabajaEnElCentro = Empresa.CrearComoContraparte("Servicios del Ebro S.L.", "B10380244");
    private readonly Centro _centro;

    public ObtenerDatosDeFilasContratoAccesoQueryTests()
    {
        _empresas.ListaEmpresas.Add(TenantDeEntidad.Fijar(_clienteEmpresarial, _tenant));
        _empresas.ListaEmpresas.Add(TenantDeEntidad.Fijar(_empresaContratista, _tenant));
        _empresas.ListaEmpresas.Add(TenantDeEntidad.Fijar(_empresaQueTrabajaEnElCentro, _tenant));
        _centro = TenantDeEntidad.Fijar(new Centro(_clienteEmpresarial.Id, _empresaQueTrabajaEnElCentro.Id, "Planta Zaragoza Norte"), _tenant);
        _centros.ListaCentros.Add(_centro);
    }

    [Fact]
    public async Task La_peticion_Inbound_solo_proyecta_los_contratos_pedidos_del_Tenant_y_dentro_de_la_cartera()
    {
        var visible = CrearContrato(_tenant, _clienteEmpresarial.Id);
        var fueraDeCartera = CrearContrato(_tenant, Guid.NewGuid());
        var deOtroTenant = CrearContrato(Guid.NewGuid(), _clienteEmpresarial.Id);
        CrearContrato(_tenant, _clienteEmpresarial.Id);

        var datos = await LeerAsync(PapelActivo.Inbound, new CarteraInbound(_clienteEmpresarial.Id, [_centro.Id]),
            visible.Id, fueraDeCartera.Id, deOtroTenant.Id);

        datos.Should().ContainSingle().Which.Should().Be(new DatosFilaContratoAccesoDto(
            visible.Id, _empresaContratista.RazonSocial, _empresaContratista.Cif, _centro.Nombre, _clienteEmpresarial.RazonSocial));
    }

    /// <summary>
    /// La titular de un Centro propio es la Empresa propia: el nombre no llega ni al rol que solo lee, que no puede preguntar
    /// qué Centros son propios (issue 748).
    /// </summary>
    [Theory]
    [InlineData(PapelActivo.TenantDeOrigen)]
    [InlineData(PapelActivo.Inbound)]
    public async Task Un_Centro_propio_conserva_su_nombre_y_no_presenta_la_Empresa_propia_como_Cliente_empresarial(PapelActivo papel)
    {
        var propia = TenantDeEntidad.Fijar(new Empresa("Bodegas del Ebro S.L.", "B10380202"), _tenant);
        _empresas.ListaEmpresas.Add(propia);
        var centro = TenantDeEntidad.Fijar(new Centro(propia.Id, propia.Id, "Nave propia"), _tenant);
        _centros.ListaCentros.Add(centro);
        var contrato = TenantDeEntidad.Fijar(
            ContratoAcceso.Crear(propia.Id, centro.Id, _empresaContratista.Id, new DateOnly(2026, 3, 1), null, null), _tenant);
        _contratos.ListaContratos.Add(contrato);

        var datos = await LeerAsync(papel, new AlcanceDatosServiceFalso(), contrato.Id);

        datos.Should().ContainSingle().Which.Should().Be(new DatosFilaContratoAccesoDto(
            contrato.Id, _empresaContratista.RazonSocial, _empresaContratista.Cif, "Nave propia", null));
    }

    [Fact]
    public async Task Un_Centro_fuera_del_ambito_efectivo_no_aporta_sus_datos_a_la_fila()
    {
        var visible = CrearContrato(_tenant, _clienteEmpresarial.Id);

        var datos = await LeerAsync(PapelActivo.Inbound, new CarteraInbound(_clienteEmpresarial.Id, []), visible.Id);

        datos.Should().ContainSingle().Which.Should().Be(new DatosFilaContratoAccesoDto(
            visible.Id, _empresaContratista.RazonSocial, _empresaContratista.Cif, null, null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dice_si_el_Centro_esta_de_baja_y_no_lo_confunde_con_uno_que_no_se_ve(bool deBaja)
    {
        var visible = CrearContrato(_tenant, _clienteEmpresarial.Id);
        if (deBaja)
            _contratos.CentrosDeBaja.Add(visible.CentroId);

        var datos = await LeerAsync(PapelActivo.Inbound, new CarteraInbound(_clienteEmpresarial.Id, []), visible.Id);

        var fila = datos.Should().ContainSingle().Which;
        (fila.CentroNombre, fila.CentroDeBaja).Should().Be((null, deBaja));
    }

    [Fact]
    public async Task El_mismo_contrato_visible_proyecta_la_Empresa_contratista_segun_el_papel_activo()
    {
        var visible = CrearContrato(_tenant, _clienteEmpresarial.Id);
        var sinEmpresaContratista = new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: [_clienteEmpresarial.Id], centroIdsVisibles: [_centro.Id], empresaIdsVisibles: []);
        var conEmpresaContratista = new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: [_clienteEmpresarial.Id], centroIdsVisibles: [_centro.Id], empresaIdsVisibles: [_empresaContratista.Id]);
        var filaCompleta = new DatosFilaContratoAccesoDto(
            visible.Id, _empresaContratista.RazonSocial, _empresaContratista.Cif, _centro.Nombre, _clienteEmpresarial.RazonSocial);

        var origenSinEmpresa = await LeerAsync(PapelActivo.TenantDeOrigen, sinEmpresaContratista, visible.Id);
        var origenConEmpresa = await LeerAsync(PapelActivo.TenantDeOrigen, conEmpresaContratista, visible.Id);
        var inbound = await LeerAsync(PapelActivo.Inbound, sinEmpresaContratista, visible.Id);

        origenSinEmpresa.Should().ContainSingle().Which.Should().Be(filaCompleta with { EmpresaNombre = null, EmpresaCif = null });
        origenConEmpresa.Should().ContainSingle().Which.Should().Be(filaCompleta);
        inbound.Should().ContainSingle().Which.Should().Be(filaCompleta);
    }

    [Theory]
    [InlineData(EstadoParticipacionContrato.Activa)]
    [InlineData(EstadoParticipacionContrato.Retirada)]
    [InlineData(EstadoParticipacionContrato.Anulada)]
    public async Task Con_papel_Inbound_se_buscan_ambas_razones_sociales_y_solo_el_CIF_de_la_principal(EstadoParticipacionContrato estado)
    {
        var contrato = CrearContrato(_tenant, _clienteEmpresarial.Id);
        var primera = contrato.Participaciones.Single();
        var ahora = new DateTime(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc);
        var alta = estado == EstadoParticipacionContrato.Anulada ? new DateOnly(2026, 3, 15) : contrato.FechaInicio;
        var segunda = contrato.AnadirParticipacion(_empresaQueTrabajaEnElCentro.Id, alta);
        if (estado == EstadoParticipacionContrato.Retirada)
            contrato.RetirarParticipacion(_empresaQueTrabajaEnElCentro.Id, new DateOnly(2026, 3, 9), Guid.NewGuid(), ahora);
        if (estado == EstadoParticipacionContrato.Anulada)
            contrato.AnularParticipacion(_empresaQueTrabajaEnElCentro.Id, Guid.NewGuid(), ahora);
        var fueraDeCartera = CrearContrato(_tenant, Guid.NewGuid());
        var cartera = new CarteraInbound(_clienteEmpresarial.Id, [_centro.Id]);

        var lista = await LeerAsync(PapelActivo.Inbound, cartera, contrato.Id);
        var indice = await LeerIndiceAsync(PapelActivo.Inbound, cartera, contrato.Id, fueraDeCartera.Id);
        var ficha = await LeerFichaAsync(PapelActivo.Inbound, cartera, contrato.Id, fueraDeCartera.Id);

        lista.Single().NombresPorParticipacion.Should().BeNull();
        lista.Single().EmpresasParaBusqueda.Should().BeEmpty();
        var fila = indice.Should().ContainSingle().Which;
        fila.NombresPorParticipacion.Should().BeNull();
        fila.EmpresasParaBusqueda.Should().BeEquivalentTo([
            new EmpresaParaBusquedaDto(_empresaContratista.RazonSocial, _empresaContratista.Cif),
            new EmpresaParaBusquedaDto(_empresaQueTrabajaEnElCentro.RazonSocial, null)
        ]);
        ficha.Single().EmpresasParaBusqueda.Should().BeEmpty();
        ficha.Should().ContainSingle().Which.NombresPorParticipacion.Should().BeEquivalentTo(new Dictionary<Guid, string>
        {
            [primera.Id] = _empresaContratista.RazonSocial,
            [segunda.Id] = _empresaQueTrabajaEnElCentro.RazonSocial
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task En_origen_solo_se_envia_la_Participacion_cuya_Empresa_es_visible(bool visibleLaInicial)
    {
        var contrato = CrearContrato(_tenant, _clienteEmpresarial.Id);
        var primera = contrato.Participaciones.Single();
        var segunda = contrato.AnadirParticipacion(_empresaQueTrabajaEnElCentro.Id, contrato.FechaInicio);
        var empresa = visibleLaInicial ? _empresaContratista : _empresaQueTrabajaEnElCentro;
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: [_clienteEmpresarial.Id], centroIdsVisibles: [_centro.Id], empresaIdsVisibles: [empresa.Id]);

        var indice = (await LeerIndiceAsync(PapelActivo.TenantDeOrigen, cartera, contrato.Id)).Single();
        var ficha = (await LeerFichaAsync(PapelActivo.TenantDeOrigen, cartera, contrato.Id)).Single();

        indice.EmpresasParaBusqueda.Should().Equal(new EmpresaParaBusquedaDto(empresa.RazonSocial, ficha.EmpresaCif));
        ficha.EmpresaNombre.Should().Be(visibleLaInicial ? _empresaContratista.RazonSocial : null);
        ficha.EmpresaCif.Should().Be(visibleLaInicial ? _empresaContratista.Cif : null);
        ficha.NombresPorParticipacion.Should().BeEquivalentTo(new Dictionary<Guid, string>
        {
            [visibleLaInicial ? primera.Id : segunda.Id] = empresa.RazonSocial
        });
    }

    [Fact]
    public async Task El_historial_nombra_la_retirada_y_la_anulada_de_la_misma_Empresa_sin_nombrar_la_dada_de_baja()
    {
        var contrato = CrearContrato(_tenant, _clienteEmpresarial.Id);
        var retirada = contrato.AnadirParticipacion(_empresaQueTrabajaEnElCentro.Id, contrato.FechaInicio);
        var ahora = new DateTime(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc);
        contrato.RetirarParticipacion(_empresaQueTrabajaEnElCentro.Id, new DateOnly(2026, 3, 9), Guid.NewGuid(), ahora);
        var anulada = contrato.AnadirParticipacion(_empresaQueTrabajaEnElCentro.Id, new DateOnly(2026, 3, 15), TratamientoRequisitosReingreso.Conservar, Guid.NewGuid(), ahora);
        contrato.AnularParticipacion(_empresaQueTrabajaEnElCentro.Id, Guid.NewGuid(), ahora);
        _empresaContratista.MarcarComoEliminado(Guid.NewGuid());

        var cartera = new AlcanceDatosServiceFalso();
        var ficha = (await LeerFichaAsync(PapelActivo.Inbound, cartera, contrato.Id)).Single();
        var indice = (await LeerIndiceAsync(PapelActivo.Inbound, cartera, contrato.Id)).Single();

        indice.EmpresasParaBusqueda.Should().Equal(
            new EmpresaParaBusquedaDto(_empresaQueTrabajaEnElCentro.RazonSocial, null));
        ficha.NombresPorParticipacion.Should().BeEquivalentTo(new Dictionary<Guid, string>
        {
            [retirada.Id] = _empresaQueTrabajaEnElCentro.RazonSocial,
            [anulada.Id] = _empresaQueTrabajaEnElCentro.RazonSocial
        });
    }

    [Fact]
    public async Task Una_Empresa_contratista_de_otro_Tenant_no_aporta_razon_social_ni_CIF()
    {
        var visible = CrearContrato(_tenant, _clienteEmpresarial.Id);
        TenantDeEntidad.Fijar(_empresaContratista, Guid.NewGuid());

        var datos = await LeerAsync(PapelActivo.Inbound, new AlcanceDatosServiceFalso(), visible.Id);

        datos.Should().ContainSingle().Which.Should().Be(new DatosFilaContratoAccesoDto(
            visible.Id, null, null, _centro.Nombre, _clienteEmpresarial.RazonSocial));
    }

    [Fact]
    public async Task Un_Cliente_empresarial_del_Centro_de_otro_Tenant_oculta_los_dos_nombres()
    {
        var visible = CrearContrato(_tenant, _clienteEmpresarial.Id);
        TenantDeEntidad.Fijar(_clienteEmpresarial, Guid.NewGuid());

        var datos = await LeerAsync(PapelActivo.Inbound, new AlcanceDatosServiceFalso(), visible.Id);

        datos.Should().ContainSingle().Which.Should().Be(new DatosFilaContratoAccesoDto(
            visible.Id, _empresaContratista.RazonSocial, _empresaContratista.Cif, null, null));
    }

    [Fact]
    public async Task Un_Centro_de_otro_Tenant_no_aporta_su_nombre_ni_el_del_Cliente_empresarial()
    {
        var visible = CrearContrato(_tenant, _clienteEmpresarial.Id);
        TenantDeEntidad.Fijar(_centro, Guid.NewGuid());

        var datos = await LeerAsync(PapelActivo.Inbound, new AlcanceDatosServiceFalso(), visible.Id);

        datos.Should().ContainSingle().Which.Should().Be(new DatosFilaContratoAccesoDto(
            visible.Id, _empresaContratista.RazonSocial, _empresaContratista.Cif, null, null));
    }

    [Theory]
    [InlineData(PapelActivo.TenantDeOrigen, true)]
    [InlineData(PapelActivo.TenantDeOrigen, false)]
    [InlineData(PapelActivo.Inbound, true)]
    [InlineData(PapelActivo.Inbound, false)]
    public async Task La_baja_de_una_Empresa_referenciada_por_el_Centro_oculta_los_dos_nombres_y_conserva_la_fila(
        PapelActivo papel, bool bajaDelClienteEmpresarial)
    {
        var visible = CrearContrato(_tenant, _clienteEmpresarial.Id);
        var empresaDeBaja = bajaDelClienteEmpresarial ? _clienteEmpresarial : _empresaQueTrabajaEnElCentro;
        empresaDeBaja.MarcarComoEliminado(Guid.NewGuid());

        var datos = await LeerAsync(papel, new AlcanceDatosServiceFalso(), visible.Id);

        datos.Should().ContainSingle().Which.Should().Be(new DatosFilaContratoAccesoDto(
            visible.Id, _empresaContratista.RazonSocial, _empresaContratista.Cif, null, null));
    }

    private ContratoAcceso CrearContrato(Guid tenantId, Guid clienteEmpresarialId)
    {
        var contrato = ContratoAcceso.Crear(
            clienteEmpresarialId, _centro.Id, _empresaContratista.Id, new DateOnly(2026, 3, 1), null, null);
        _contratos.ListaContratos.Add(TenantDeEntidad.Fijar(contrato, tenantId));
        return contrato;
    }

    private Task<IReadOnlyList<DatosFilaContratoAccesoDto>> LeerAsync(
        PapelActivo papel, IAlcanceDatosService cartera, params Guid[] contratoIds) =>
        LeerAsync(papel, cartera, new ObtenerDatosDeFilasContratoAccesoQuery(contratoIds));

    private Task<IReadOnlyList<DatosFilaContratoAccesoDto>> LeerIndiceAsync(
        PapelActivo papel, IAlcanceDatosService cartera, params Guid[] contratoIds) =>
        LeerAsync(papel, cartera, new ObtenerDatosDeFilasContratoAccesoQuery(contratoIds) { IncluirEmpresasParaBusqueda = true });

    private Task<IReadOnlyList<DatosFilaContratoAccesoDto>> LeerFichaAsync(
        PapelActivo papel, IAlcanceDatosService cartera, params Guid[] contratoIds) =>
        LeerAsync(papel, cartera, new ObtenerDatosDeFilasContratoAccesoQuery(contratoIds) { IncluirNombresDeParticipaciones = true });

    private Task<IReadOnlyList<DatosFilaContratoAccesoDto>> LeerAsync(
        PapelActivo papel, IAlcanceDatosService cartera, ObtenerDatosDeFilasContratoAccesoQuery peticion)
    {
        var handler = new ObtenerDatosDeFilasContratoAccesoQueryHandler(
            _contratos, _centros, _empresas, cartera, new AutorizacionInboundQuePermite(),
            new TenantActualFijo(_tenant), new UsuarioConPapel(papel));
        return new AmbitoInboundBehavior<ObtenerDatosDeFilasContratoAccesoQuery, IReadOnlyList<DatosFilaContratoAccesoDto>>()
            .Handle(peticion, ct => handler.Handle(peticion, ct), CancellationToken.None);
    }

    private sealed class UsuarioConPapel(PapelActivo papel) : CurrentUserServiceFalso(), ICurrentUserService
    {
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }

    // Con papel Inbound, el ámbito de cartera solo está disponible durante la petición Inbound.
    private sealed class CarteraInbound(Guid clienteEmpresarialId, IReadOnlyList<Guid> centroIds)
        : AlcanceDatosServiceFalso(tieneAccesoTotal: false), IAlcanceDatosService
    {
        public new Task<IReadOnlyList<Guid>?> ObtenerClienteIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Guid>?>(AmbitoPeticionInbound.Activo ? [clienteEmpresarialId] : []);

        public new Task<IReadOnlyList<Guid>?> ObtenerCentroIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Guid>?>(AmbitoPeticionInbound.Activo ? centroIds : []);
    }
}
