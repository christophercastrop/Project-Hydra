using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DarDeAltaEmpresaContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEmpresasContratistas;
using CaeManager.Application.Tests.Documentos;
using EmpresaRepositorioFalso = CaeManager.Application.Tests.Clientes.EmpresaRepositorioFalso;
using UnitOfWorkFalso = CaeManager.Application.Tests.Clientes.UnitOfWorkFalso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// Alta mínima de una Empresa contratista (B-06) y el selector del paso 1 del alta de un contrato de acceso. Q-2: un CIF que
/// ya es de una Empresa contraparte del mismo Tenant se reutiliza; uno de otro Tenant no se ve ni se reutiliza. Aquí el
/// Tenant lo simula el repositorio falso (<see cref="EmpresaRepositorioFalso.TenantPropietarioId"/>), igual que la consulta
/// real por los índices únicos; el aislamiento de verdad (filtro de EF y RLS bajo <c>cae_app_runtime</c>) lo prueba
/// <c>AltaEmpresaContratistaBajoRuntimeTests</c> de IntegrationTests.
/// </summary>
public class DarDeAltaEmpresaContratistaCommandTests
{
    private const string CifLibre = "B10380186";
    private const string CifContraparte = "B10380194";
    private const string CifPropia = "B10380202";

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly EmpresaRepositorioFalso _repositorio = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();

    public DarDeAltaEmpresaContratistaCommandTests() => _repositorio.TenantPropietarioId = _tenant;

    private static void FijarTenant(Empresa empresa, Guid tenantId) =>
        typeof(EntidadConTenant).GetProperty(nameof(Empresa.TenantId))!.SetValue(empresa, tenantId);

    private Empresa Sembrar(Empresa empresa, Guid? tenantId = null)
    {
        FijarTenant(empresa, tenantId ?? _tenant);
        _repositorio.Empresas.Add(empresa);
        return empresa;
    }

    private DarDeAltaEmpresaContratistaCommandHandler Handler(IAutorizacionInbound? autorizacion = null) =>
        new(_repositorio, _unitOfWork, autorizacion ?? new AutorizacionInboundQuePermite());

    [Fact]
    public async Task Con_un_CIF_nuevo_crea_una_Empresa_contraparte_sin_rol_y_la_devuelve()
    {
        var resultado = await Handler().Handle(new DarDeAltaEmpresaContratistaCommand(CifLibre, "Montajes Moncayo S.L."), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var creada = _repositorio.Empresas.Should().ContainSingle().Subject;
        resultado.Valor.Should().Be(new EmpresaContratistaDadaDeAlta(creada.Id, "Montajes Moncayo S.L.", CifLibre, Reutilizada: false));
        creada.EsPropia.Should().BeFalse("una Empresa contratista no es la Empresa propia del Tenant ni cuenta para D-P11");
        creada.EsCritico.Should().BeNull("no nace como Cliente empresarial de Outbound");
        creada.NivelServicio.Should().BeNull("no nace como Subcontrata de Outbound");
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Con_el_CIF_de_una_Empresa_contraparte_del_mismo_Tenant_la_reutiliza_sin_crear_ni_cambiar_nada()
    {
        var existente = Sembrar(Empresa.CrearComoSubcontrata("Excavaciones Ebro S.L.", CifContraparte, "Gestionada"));

        var resultado = await Handler().Handle(
            new DarDeAltaEmpresaContratistaCommand(" b10380194 ", "Otro nombre escrito a mano"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(new EmpresaContratistaDadaDeAlta(existente.Id, "Excavaciones Ebro S.L.", CifContraparte, Reutilizada: true));
        existente.RazonSocial.Should().Be("Excavaciones Ebro S.L.", "la razón social escrita no reescribe la Empresa que ya existe");
        _repositorio.Empresas.Should().ContainSingle();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Una_Empresa_contraparte_de_otro_Tenant_con_el_mismo_CIF_no_se_reutiliza_y_se_crea_la_del_Tenant_actual()
    {
        var ajena = Sembrar(Empresa.CrearComoContraparte("Excavaciones Ebro S.L.", CifContraparte), tenantId: Guid.NewGuid());

        // Otra razón social: el doble de ExisteConRazonSocialAsync no filtra por Tenant (la consulta real, sí).
        var resultado = await Handler().Handle(
            new DarDeAltaEmpresaContratistaCommand(CifContraparte, "Excavaciones Ebro Aragón S.L."), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Reutilizada.Should().BeFalse();
        resultado.Valor.Id.Should().NotBe(ajena.Id, "el Id de una Empresa de otro Tenant no sale nunca de este alta");
        _repositorio.Empresas.Should().HaveCount(2);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Con_el_CIF_de_una_Empresa_contraparte_dada_de_baja_pide_restaurarla_sin_guardar()
    {
        var baja = Sembrar(Empresa.CrearComoContraparte("Excavaciones Ebro S.L.", CifContraparte));
        baja.MarcarComoEliminado(Guid.NewGuid());

        var resultado = await Handler().Handle(new DarDeAltaEmpresaContratistaCommand(CifContraparte, "Excavaciones Ebro S.L."), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Empresa.CifDeBaja");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Con_el_CIF_de_la_Empresa_propia_del_Tenant_falla_sin_guardar()
    {
        Sembrar(new Empresa("Valida Propia S.L.", CifPropia));

        var resultado = await Handler().Handle(new DarDeAltaEmpresaContratistaCommand(CifPropia, "Valida Propia S.L."), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("EmpresaContratista.EsEmpresaPropia");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Con_un_CIF_nuevo_y_la_razon_social_de_otra_Empresa_del_Tenant_falla_sin_guardar()
    {
        Sembrar(Empresa.CrearComoContraparte("Excavaciones Ebro S.L.", CifContraparte));

        var resultado = await Handler().Handle(new DarDeAltaEmpresaContratistaCommand(CifLibre, "excavaciones ebro s.l."), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Empresa.RazonSocialDuplicada");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Sin_la_capacidad_de_gestionar_Inbound_no_busca_ni_guarda()
    {
        Sembrar(Empresa.CrearComoContraparte("Excavaciones Ebro S.L.", CifContraparte));
        var autorizacion = new AutorizacionQueNiega();

        var resultado = await Handler(autorizacion).Handle(
            new DarDeAltaEmpresaContratistaCommand(CifContraparte, "Excavaciones Ebro S.L."), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(AutorizacionInboundErrores.SinCapacidad.Codigo, "ni siquiera la reutilización revela si el CIF existe");
        autorizacion.Pedidas.Should().Equal(CapacidadInbound.GestionarInbound);
        _repositorio.ConsultasDeDuplicadoUnitarias.Should().Be(0);
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData("", "Montajes Moncayo S.L.", nameof(DarDeAltaEmpresaContratistaCommand.Cif))]
    [InlineData("B10380187", "Montajes Moncayo S.L.", nameof(DarDeAltaEmpresaContratistaCommand.Cif))]
    [InlineData(CifLibre, "  ", nameof(DarDeAltaEmpresaContratistaCommand.RazonSocial))]
    public void El_validador_exige_un_CIF_o_NIF_valido_y_la_razon_social(string cif, string razonSocial, string campo)
    {
        var resultado = new DarDeAltaEmpresaContratistaCommandValidator().Validate(new DarDeAltaEmpresaContratistaCommand(cif, razonSocial));

        resultado.IsValid.Should().BeFalse();
        resultado.Errors.Select(e => e.PropertyName).Should().Contain(campo);
    }

    [Theory]
    [InlineData(CifLibre)]
    [InlineData("12345678Z")]
    public void El_validador_admite_el_CIF_de_una_empresa_y_el_DNI_de_un_autonomo(string cif) =>
        new DarDeAltaEmpresaContratistaCommandValidator().Validate(new DarDeAltaEmpresaContratistaCommand(cif, "Montajes Moncayo S.L."))
            .IsValid.Should().BeTrue();

    // ── Selector del paso 1 ──────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task El_selector_lista_las_Empresas_contraparte_sin_baja_por_razon_social_y_deja_fuera_la_propia()
    {
        var contexto = new EmpresasQueryContextFalso();
        var subcontrata = Empresa.CrearComoSubcontrata("Zeta Montajes S.L.", CifContraparte, "Gestionada");
        var contraparte = Empresa.CrearComoContraparte("Alfa Andamios S.L.", CifLibre);
        var baja = Empresa.CrearComoContraparte("Beta Bajas S.L.", "B10380210");
        baja.MarcarComoEliminado(Guid.NewGuid());
        contexto.ListaEmpresas.AddRange([subcontrata, new Empresa("Valida Propia S.L.", CifPropia), contraparte, baja]);

        var opciones = await new ObtenerEmpresasContratistasQueryHandler(contexto, new AutorizacionInboundQuePermite())
            .Handle(new ObtenerEmpresasContratistasQuery(), CancellationToken.None);

        opciones.Should().Equal(
            new EmpresaContratistaOpcionDto(contraparte.Id, "Alfa Andamios S.L.", CifLibre),
            new EmpresaContratistaOpcionDto(subcontrata.Id, "Zeta Montajes S.L.", CifContraparte));
    }

    [Fact]
    public async Task Sin_la_capacidad_de_gestionar_Inbound_el_selector_sale_vacio()
    {
        var contexto = new EmpresasQueryContextFalso();
        contexto.ListaEmpresas.Add(Empresa.CrearComoContraparte("Alfa Andamios S.L.", CifLibre));
        var autorizacion = new AutorizacionQueNiega();

        var opciones = await new ObtenerEmpresasContratistasQueryHandler(contexto, autorizacion)
            .Handle(new ObtenerEmpresasContratistasQuery(), CancellationToken.None);

        opciones.Should().BeEmpty();
        autorizacion.Pedidas.Should().Equal(CapacidadInbound.GestionarInbound);
    }

    private sealed class AutorizacionQueNiega : IAutorizacionInbound
    {
        public List<CapacidadInbound> Pedidas { get; } = [];

        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken)
        {
            Pedidas.Add(capacidad);
            return Task.FromResult(false);
        }
    }
}
