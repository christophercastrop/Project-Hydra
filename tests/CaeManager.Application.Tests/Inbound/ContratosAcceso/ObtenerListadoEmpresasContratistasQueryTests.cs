using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ListadoEmpresasContratistas;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.RelacionesEmpresariales;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// El listado de Empresas contratistas filtra en el servidor por Tenant propietario y por la Asignación de Cartera de quien mira.
/// El doble de Empresas no aplica el filtro de EF ni la RLS, así que el filtro de Tenant que se observa es el del handler.
/// </summary>
public class ObtenerListadoEmpresasContratistasQueryTests
{
    private static readonly DateOnly Inicio = new(2026, 3, 1);

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();

    private readonly Empresa _clienteA = Empresa.CrearComoCliente("Alfa Cliente S.A.", "B10380228", esCritico: false, notas: null, ejecutivoUsuarioId: null);
    private readonly Empresa _clienteB = Empresa.CrearComoCliente("Beta Cliente S.A.", "B10380236", esCritico: false, notas: null, ejecutivoUsuarioId: null);
    private readonly Empresa _subcontrataB = Empresa.CrearComoSubcontrata("Delta Subcontrata de B S.L.", "B10380251", "Gestionada");
    private readonly Empresa _libre = Empresa.CrearComoContraparte("Epsilon Contratista S.L.", "B10380194", "43.21");

    public ObtenerListadoEmpresasContratistasQueryTests()
    {
        foreach (var empresa in new[] { _clienteA, _clienteB, _subcontrataB, _libre })
            _empresas.ListaEmpresas.Add(TenantDeEntidad.Fijar(empresa, _tenant));
        _empresas.ListaRelacionesEmpresariales.Add(RelacionEmpresarial.Crear(_subcontrataB.Id, _clienteB.Id, DateTime.UtcNow));
    }

    private AlcanceDatosServiceFalso CarteraSoloA() =>
        new(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteA.Id], empresaIdsVisibles: [], subcontrataIdsVisibles: []);

    private async Task<IReadOnlyList<EmpresaContratistaListadoDto>> ListarAsync(
        AlcanceDatosServiceFalso alcance, bool sinTenant = false, PapelActivo papel = PapelActivo.Inbound) =>
        await new ObtenerListadoEmpresasContratistasQueryHandler(
                _contratos, _empresas, alcance, new UsuarioConPapel(papel), new AutorizacionInboundQuePermite(),
                new TenantActualFijo(sinTenant ? null : _tenant))
            .Handle(new ObtenerListadoEmpresasContratistasQuery(), CancellationToken.None);

    private void Contrato(Guid clienteId, Guid tenantId, Guid? empresaId = null) => _contratos.ListaContratos.Add(
        TenantDeEntidad.Fijar(
            ContratoAcceso.Crear(clienteId, Guid.NewGuid(), empresaId ?? _subcontrataB.Id, Inicio, null, null), tenantId));

    [Fact]
    public async Task La_Empresa_libre_con_contratos_solo_en_otra_cartera_no_sale_como_si_no_tuviera_ninguno()
    {
        Contrato(_clienteB.Id, _tenant, _libre.Id);

        (await ListarAsync(CarteraSoloA())).Select(e => e.Id).Should().NotContain(_libre.Id);

        Contrato(_clienteA.Id, _tenant, _libre.Id);

        (await ListarAsync(CarteraSoloA())).Select(e => e.Id).Should().Contain(_libre.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Fuera_del_papel_Inbound_solo_salen_los_datos_de_las_Empresas_que_ya_puede_leer(bool laPuedeLeer)
    {
        Contrato(_clienteA.Id, _tenant);
        var alcance = new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [_clienteA.Id],
            empresaIdsVisibles: laPuedeLeer ? [_subcontrataB.Id] : [], subcontrataIdsVisibles: []);

        var filas = await ListarAsync(alcance, papel: PapelActivo.TenantDeOrigen);

        var fila = filas.Should().ContainSingle(e => e.Id == _subcontrataB.Id, "la fila de un contrato visible se conserva").Subject;
        (fila.RazonSocial is not null).Should().Be(laPuedeLeer);
        (fila.Cif is not null).Should().Be(laPuedeLeer);
        filas.Select(e => e.Id).Should().NotContain(_libre.Id);
    }

    private sealed class UsuarioConPapel(PapelActivo papel) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(null);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(null);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(null);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }

    [Fact]
    public async Task Sin_Tenant_resuelto_la_lista_sale_vacia()
    {
        (await ListarAsync(new AlcanceDatosServiceFalso(), sinTenant: true)).Should().BeEmpty();
    }

    [Fact]
    public async Task No_lista_Empresas_de_otro_Tenant()
    {
        var ajena = TenantDeEntidad.Fijar(Empresa.CrearComoContraparte("Ajena Contratista S.L.", "B10380269"), Guid.NewGuid());
        _empresas.ListaEmpresas.Add(ajena);

        var ids = (await ListarAsync(new AlcanceDatosServiceFalso())).Select(e => e.Id);

        ids.Should().NotContain(ajena.Id).And.Contain(_libre.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_Empresa_de_un_contrato_solo_sale_si_el_contrato_esta_en_la_cartera(bool contratoDeA)
    {
        Contrato((contratoDeA ? _clienteA : _clienteB).Id, _tenant);

        var ids = (await ListarAsync(CarteraSoloA())).Select(e => e.Id).ToList();

        ids.Contains(_subcontrataB.Id).Should().Be(contratoDeA);
        ids.Should().Contain(_libre.Id).And.NotContain([_clienteA.Id, _clienteB.Id], "un Cliente empresarial no es Empresa contratista sin contrato");
    }

    [Theory]
    [InlineData(EstadoParticipacionContrato.Retirada, true, PapelActivo.Inbound)]
    [InlineData(EstadoParticipacionContrato.Anulada, true, PapelActivo.Inbound)]
    [InlineData(EstadoParticipacionContrato.Retirada, false, PapelActivo.Inbound)]
    [InlineData(EstadoParticipacionContrato.Retirada, true, PapelActivo.TenantDeOrigen)]
    [InlineData(EstadoParticipacionContrato.Retirada, false, PapelActivo.TenantDeOrigen)]
    public async Task La_Empresa_que_ya_no_participa_en_un_contrato_de_la_cartera_sigue_en_la_lista(
        EstadoParticipacionContrato estado, bool contratoDeA, PapelActivo papel)
    {
        var usuario = Guid.NewGuid();
        var ahora = new DateTime(2026, 4, 1, 9, 0, 0, DateTimeKind.Utc);
        var anulada = estado == EstadoParticipacionContrato.Anulada;
        var contrato = TenantDeEntidad.Fijar(
            ContratoAcceso.Crear((contratoDeA ? _clienteA : _clienteB).Id, Guid.NewGuid(), _libre.Id, Inicio, null, null), _tenant);
        var suya = contrato.AnadirParticipacion(_subcontrataB.Id, anulada ? Inicio.AddMonths(3) : Inicio, null, usuario, ahora);
        if (anulada)
            contrato.AnularParticipacion(_subcontrataB.Id, usuario, ahora);
        else
            contrato.RetirarParticipacion(_subcontrataB.Id, Inicio.AddDays(1), usuario, ahora);
        suya.Estado.Should().Be(estado);
        _contratos.ListaContratos.Add(contrato);

        var filas = await ListarAsync(CarteraSoloA(), papel: papel);

        var fila = filas.SingleOrDefault(e => e.Id == _subcontrataB.Id);
        (fila is not null).Should().Be(contratoDeA);
        // Conservar la fila no da los datos de una Empresa que quien mira no puede leer.
        (fila?.RazonSocial is not null).Should().Be(contratoDeA && papel == PapelActivo.Inbound);
    }

    [Fact]
    public async Task Un_contrato_de_otro_Tenant_no_amplia_la_lista()
    {
        Contrato(_clienteA.Id, Guid.NewGuid());

        (await ListarAsync(CarteraSoloA())).Select(e => e.Id).Should().NotContain(_subcontrataB.Id);
    }

    [Fact]
    public async Task La_ficha_lleva_actividad_y_SPA()
    {
        var fila = (await ListarAsync(CarteraSoloA())).Single(e => e.Id == _libre.Id);

        fila.Cnae.Should().Be("43.21");
        fila.Cif.Should().Be(_libre.Cif);
    }
}