using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEmpresasContratistas;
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
/// El selector de la Empresa contratista del alta de un contrato de acceso (B-06 y excepción de lectura A-2).
/// Se comprueba el Tenant propietario contra ITenantActual además del filtro de EF y la
/// RLS (que aquí no existen: el doble de Empresas no filtra por Tenant), el papel Inbound frente a una cartera acotada, los
/// contratos de acceso eliminados y las listas null de una cartera acotada. El resto del selector (orden, bajas, Empresa
/// propia, cartera universal) lo cubre <c>DarDeAltaEmpresaContratistaCommandTests</c>.
/// <para>
/// Tenant con dos Clientes empresariales, A (en la cartera del Gestor CAE) y B (fuera), una Subcontrata de cada uno (SA, SB),
/// una Empresa contraparte C sin ninguna Relación Empresarial y la Empresa propia del Tenant.
/// </para>
/// </summary>
public class ObtenerEmpresasContratistasQueryTests
{
    private static readonly DateOnly Inicio = new(2026, 3, 1);

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();

    private readonly Empresa _clienteA = Empresa.CrearComoCliente("Alfa Cliente S.A.", "B10380228", esCritico: false, notas: null, ejecutivoUsuarioId: null);
    private readonly Empresa _clienteB = Empresa.CrearComoCliente("Beta Cliente S.A.", "B10380236", esCritico: false, notas: null, ejecutivoUsuarioId: null);
    private readonly Empresa _subcontrataA = Empresa.CrearComoSubcontrata("Gamma Subcontrata de A S.L.", "B10380244", "Gestionada");
    private readonly Empresa _subcontrataB = Empresa.CrearComoSubcontrata("Delta Subcontrata de B S.L.", "B10380251", "Gestionada");
    private readonly Empresa _sinRol = Empresa.CrearComoContraparte("Epsilon Contratista S.L.", "B10380194");
    private readonly Empresa _propia = new("Valida Propia S.L.", "B10380202");

    public ObtenerEmpresasContratistasQueryTests()
    {
        foreach (var empresa in new[] { _clienteA, _clienteB, _subcontrataA, _subcontrataB, _sinRol, _propia })
            _empresas.ListaEmpresas.Add(TenantDeEntidad.Fijar(empresa, _tenant));

        var ahora = DateTime.UtcNow;
        _empresas.ListaRelacionesEmpresariales.Add(RelacionEmpresarial.Crear(_subcontrataA.Id, _clienteA.Id, ahora));
        _empresas.ListaRelacionesEmpresariales.Add(RelacionEmpresarial.Crear(_subcontrataB.Id, _clienteB.Id, ahora));
    }

    /// <summary>Lo que devuelve IAlcanceDatosService a un Gestor CAE con Asignación de Cartera solo sobre A.</summary>
    private AlcanceDatosServiceFalso CarteraSoloA() =>
        new(tieneAccesoTotal: false, clienteIdsVisibles: [_clienteA.Id], empresaIdsVisibles: [], subcontrataIdsVisibles: [_subcontrataA.Id]);

    /// <summary>Quien mira, con el papel con el que opera el Tenant activo (B-02b).</summary>
    private sealed class Usuario(PapelActivo papel) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("GestorCae");
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>("GestorCae");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }

    private Task<IReadOnlyList<EmpresaContratistaOpcionDto>> OpcionesAsync(
        IAlcanceDatosService alcance, PapelActivo papel = PapelActivo.TenantDeOrigen, bool sinTenant = false) =>
        new ObtenerEmpresasContratistasQueryHandler(
                _empresas, _contratos, new AutorizacionInboundQuePermite(), alcance, new Usuario(papel),
                new TenantActualFijo(sinTenant ? null : _tenant))
            .Handle(new ObtenerEmpresasContratistasQuery(), CancellationToken.None);

    private async Task<IReadOnlyList<Guid>> ListarAsync(
        IAlcanceDatosService alcance, PapelActivo papel = PapelActivo.TenantDeOrigen, bool sinTenant = false)
    {
        var opciones = await OpcionesAsync(alcance, papel, sinTenant);
        return [.. opciones.Select(o => o.Id)];
    }

    // ── Tenant ───────────────────────────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sin_Tenant_resuelto_el_selector_sale_vacio_aunque_alcance_el_Tenant_entero(bool sinTenant)
    {
        var ids = await ListarAsync(new AlcanceDatosServiceFalso(), sinTenant: sinTenant);

        if (sinTenant)
            ids.Should().BeEmpty("sin Tenant resuelto falla cerrado, como el alta");
        else
            ids.Should().HaveCount(5, "con el Tenant resuelto y el Tenant entero, todas las contraparte menos la Empresa propia");
    }

    [Fact]
    public async Task Una_contraparte_sin_rol_de_otro_Tenant_no_sale_aunque_el_doble_no_filtre_por_Tenant()
    {
        var ajena = TenantDeEntidad.Fijar(Empresa.CrearComoContraparte("Ajena Contratista S.L.", "B10380269"), Guid.NewGuid());
        _empresas.ListaEmpresas.Add(ajena);

        var ids = await ListarAsync(new AlcanceDatosServiceFalso());

        ids.Should().NotContain(ajena.Id).And.Contain(_sinRol.Id);
    }

    // ── Papel Inbound frente a una cartera acotada ───────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_papel_Inbound_y_cartera_solo_sobre_A_lista_la_contratista_de_un_contrato_de_A_y_no_la_de_uno_de_B(bool contratoDeA)
    {
        var clienteDelContrato = contratoDeA ? _clienteA : _clienteB;
        _contratos.ListaContratos.Add(ContratoAcceso.Crear(clienteDelContrato.Id, Guid.NewGuid(), _subcontrataB.Id, Inicio, null, null));

        var ids = await ListarAsync(CarteraSoloA(), PapelActivo.Inbound);

        // Por razón social: Delta (SB), Epsilon (C). Ni A, ni SA de su cartera de Outbound: el papel Inbound no los abre (B-03).
        if (contratoDeA)
            ids.Should().Equal(_subcontrataB.Id, _sinRol.Id);
        else
            ids.Should().Equal(_sinRol.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_papel_Inbound_la_Empresa_de_otra_participacion_entra_solo_si_el_contrato_esta_en_su_alcance(bool contratoDeA)
    {
        // IN-44, parte 2a: el alcance lee las participaciones, no la columna de compatibilidad del contrato. Gamma (SA)
        // entra como segunda Empresa contratista; con la cartera solo sobre A, un contrato de B no la abre.
        var clienteDelContrato = contratoDeA ? _clienteA : _clienteB;
        var contrato = ContratoAcceso.Crear(clienteDelContrato.Id, Guid.NewGuid(), _subcontrataB.Id, Inicio, null, null);
        contrato.AnadirParticipacion(_subcontrataA.Id, Inicio.AddDays(1));
        _contratos.ListaContratos.Add(contrato);

        var ids = await ListarAsync(CarteraSoloA(), PapelActivo.Inbound);

        // Por razón social: Delta (SB), Epsilon (C), Gamma (SA).
        if (contratoDeA)
            ids.Should().Equal(_subcontrataB.Id, _sinRol.Id, _subcontrataA.Id);
        else
            ids.Should().Equal(_sinRol.Id);
    }

    [Fact]
    public async Task Con_papel_Inbound_una_participacion_retirada_sigue_habilitando_a_su_contratista()
    {
        // Como la Empresa contratista de un contrato cerrado: sigue siendo una Empresa contratista conocida del Tenant.
        var contrato = ContratoAcceso.Crear(_clienteA.Id, Guid.NewGuid(), _subcontrataB.Id, Inicio, null, null);
        contrato.AnadirParticipacion(_subcontrataA.Id, Inicio);
        contrato.RetirarParticipacion(_subcontrataB.Id, Inicio, Guid.NewGuid(), DateTime.UtcNow);
        _contratos.ListaContratos.Add(contrato);

        var ids = await ListarAsync(CarteraSoloA(), PapelActivo.Inbound);

        ids.Should().Equal(_subcontrataB.Id, _sinRol.Id, _subcontrataA.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_papel_Inbound_un_contrato_de_acceso_eliminado_no_habilita_a_su_contratista(bool eliminado)
    {
        // Lo excluye el filtro global de soft delete de ContratoAcceso (CaeManagerDbContext.AplicarFiltroTenantConSoftDelete), que
        // el doble reproduce.
        var contrato = ContratoAcceso.Crear(_clienteA.Id, Guid.NewGuid(), _subcontrataB.Id, Inicio, null, null);
        if (eliminado)
            contrato.MarcarComoEliminado(Guid.NewGuid());
        _contratos.ListaContratos.Add(contrato);

        var ids = await ListarAsync(new AlcanceDatosServiceFalso(), PapelActivo.Inbound);

        if (eliminado)
            ids.Should().Equal(_sinRol.Id);
        else
            ids.Should().Equal(_subcontrataB.Id, _sinRol.Id);
    }

    // ── Otro papel con una cartera acotada ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task En_origen_con_cartera_de_lista_el_selector_muestra_la_contraparte_libre_y_la_de_un_contrato_visible()
    {
        // SB queda fuera de la cartera de Empresas y solo entra por la segunda participación del contrato de A.
        var contrato = TenantDeEntidad.Fijar(ContratoAcceso.Crear(_clienteA.Id, Guid.NewGuid(), _subcontrataA.Id, Inicio, null, null), _tenant);
        contrato.AnadirParticipacion(_subcontrataB.Id, Inicio);
        _contratos.ListaContratos.Add(contrato);

        var opciones = await OpcionesAsync(CarteraSoloA());

        opciones.Should().Equal(
            new EmpresaContratistaOpcionDto(_clienteA.Id, _clienteA.RazonSocial, _clienteA.Cif),
            new EmpresaContratistaOpcionDto(_subcontrataB.Id, _subcontrataB.RazonSocial, _subcontrataB.Cif),
            new EmpresaContratistaOpcionDto(_sinRol.Id, _sinRol.RazonSocial, _sinRol.Cif),
            new EmpresaContratistaOpcionDto(_subcontrataA.Id, _subcontrataA.RazonSocial, _subcontrataA.Cif));
    }

    [Fact]
    public void La_opcion_del_selector_solo_expone_el_Id_la_razon_social_y_el_CIF()
    {
        var tipo = typeof(EmpresaContratistaOpcionDto);
        tipo.GetProperties().Select(p => p.Name).Should().BeEquivalentTo(
            ["Id", "RazonSocial", "Cif"], "A-2 excluye cualquier otro dato, incluidos recuentos y documentos");
        tipo.GetFields().Should().BeEmpty();
    }

    [Fact]
    public async Task En_origen_un_contrato_fuera_de_cartera_eliminado_o_de_otro_Tenant_no_amplia_el_selector()
    {
        ContratoAcceso Contrato(Guid clienteEmpresarialId, Guid tenantId) =>
            TenantDeEntidad.Fijar(ContratoAcceso.Crear(clienteEmpresarialId, Guid.NewGuid(), _subcontrataB.Id, Inicio, null, null), tenantId);

        var eliminado = Contrato(_clienteA.Id, _tenant);
        eliminado.MarcarComoEliminado(Guid.NewGuid());
        _contratos.ListaContratos.AddRange([Contrato(_clienteB.Id, _tenant), eliminado, Contrato(_clienteA.Id, Guid.NewGuid())]);

        var ids = await ListarAsync(CarteraSoloA());

        ids.Should().NotContain(_subcontrataB.Id);
    }

    [Fact]
    public async Task Con_cartera_solo_sobre_A_lista_A_su_Subcontrata_y_las_contraparte_sin_rol()
    {
        var ids = await ListarAsync(CarteraSoloA());

        ids.Should().Equal(_clienteA.Id, _sinRol.Id, _subcontrataA.Id);
    }

    [Fact]
    public async Task Con_cartera_acotada_y_listas_null_sin_el_Tenant_entero_solo_lista_las_contraparte_sin_rol()
    {
        _contratos.ListaContratos.Add(TenantDeEntidad.Fijar(
            ContratoAcceso.Crear(_clienteA.Id, Guid.NewGuid(), _subcontrataB.Id, Inicio, null, null), _tenant));

        var ids = await ListarAsync(new CarteraAcotadaConListasNull());

        ids.Should().Equal(_sinRol.Id);
    }

    // ── R2-01: un Cliente empresarial o una Subcontrata de Outbound sin ninguna Relación Empresarial no es contraparte libre ──
    //
    // Auditoría multi-Tenant de Inbound del 2026-12-10, R2-01: un Cliente empresarial recién dado de alta en Outbound (y una
    // Subcontrata sin nadie para quien trabaje) no tiene ninguna Relación Empresarial; antes entraba por la rama de la
    // contraparte libre y su Id, razón social y CIF salían en el selector fuera de la Asignación de Cartera.

    private (Empresa Cliente, Empresa Subcontrata) SembrarOutboundSinRelaciones()
    {
        var cliente = TenantDeEntidad.Fijar(
            Empresa.CrearComoCliente("Kappa Cliente Nuevo S.A.", "B10380285", esCritico: false, notas: null, ejecutivoUsuarioId: null), _tenant);
        var subcontrata = TenantDeEntidad.Fijar(Empresa.CrearComoSubcontrata("Lambda Subcontrata Suelta S.L.", "B10380293", "Gestionada"), _tenant);
        _empresas.ListaEmpresas.Add(cliente);
        _empresas.ListaEmpresas.Add(subcontrata);
        return (cliente, subcontrata);
    }

    [Fact]
    public async Task Con_cartera_solo_sobre_A_un_Cliente_empresarial_o_una_Subcontrata_sin_relaciones_no_salen_y_lo_de_su_cartera_si()
    {
        var (cliente, subcontrata) = SembrarOutboundSinRelaciones();

        var ids = await ListarAsync(CarteraSoloA());

        ids.Should().NotContain([cliente.Id, subcontrata.Id], "fuera de su cartera y sin rol de Inbound no son contraparte libre (R2-01)");
        ids.Should().Equal([_clienteA.Id, _sinRol.Id, _subcontrataA.Id], "lo que sí puede elegir sigue saliendo");
    }

    [Fact]
    public async Task Con_papel_Inbound_un_Cliente_empresarial_o_una_Subcontrata_sin_relaciones_no_salen_y_la_contraparte_libre_si()
    {
        var (cliente, subcontrata) = SembrarOutboundSinRelaciones();

        var ids = await ListarAsync(new AlcanceDatosServiceFalso(), PapelActivo.Inbound);

        ids.Should().Equal([_sinRol.Id], "con papel Inbound no se nombra ninguna Empresa con rol de Outbound que no sea ya Empresa contratista (R2-01)");
        ids.Should().NotContain([cliente.Id, subcontrata.Id]);
    }

    [Fact]
    public async Task Con_papel_Inbound_un_Cliente_empresarial_sin_relaciones_que_ya_es_Empresa_contratista_de_un_contrato_suyo_si_sale()
    {
        // La vía de las participaciones no cambia: una Empresa que ya es Empresa contratista de un contrato de acceso que ve
        // sigue siendo elegible, tenga o no rol de Outbound.
        var (cliente, _) = SembrarOutboundSinRelaciones();
        _contratos.ListaContratos.Add(ContratoAcceso.Crear(_clienteA.Id, Guid.NewGuid(), cliente.Id, Inicio, null, null));

        var ids = await ListarAsync(CarteraSoloA(), PapelActivo.Inbound);

        // Por razón social: Epsilon (C), Kappa (el Cliente empresarial nuevo).
        ids.Should().Equal(_sinRol.Id, cliente.Id);
    }

    [Fact]
    public async Task Control_con_el_Tenant_entero_el_Cliente_empresarial_y_la_Subcontrata_sin_relaciones_si_salen()
    {
        // Control positivo: el selector sí puede ver las dos Empresas sembradas; si no salen arriba es por el alcance, no por el
        // escenario.
        var (cliente, subcontrata) = SembrarOutboundSinRelaciones();

        var ids = await ListarAsync(new AlcanceDatosServiceFalso());

        ids.Should().Contain([cliente.Id, subcontrata.Id, _sinRol.Id]);
    }
}
