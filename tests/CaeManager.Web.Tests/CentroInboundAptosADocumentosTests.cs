using Bunit;
using CaeManager.Web.Features.Inbound.CentroInbound;
using CaeManager.Web.Features.Inbound.CentroInbound.Pages;
using CaeManager.Web.Features.Inbound.Validacion;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>De un Trabajador que no puede entrar a sus documentos por validar.</summary>
public partial class CentroInboundPantallasTests
{
    private static TrabajadorAptoHoy NoApto(bool conRequisito = true, bool porSuEmpresa = false) =>
        Apto("Iván Bescós Lacasa", EstadoAptitudHoy.NoApto, conRequisito ? "Seguro de responsabilidad civil" : null) with
        {
            ContratoAccesoId = ContratoId,
            ConRequisito = conRequisito,
            BloqueaLaEmpresaContratista = porSuEmpresa,
            EmpresasContratistaIds = [EmpresaId],
        };

    [Fact]
    public async Task Quien_no_puede_entrar_lleva_a_sus_documentos()
    {
        var bloqueado = NoApto();
        Preparar(aptos: [bloqueado, Apto("Pilar Sanjuán Aznar", EstadoAptitudHoy.Apto)], contratos: Contrato());

        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

        var panel = cut.Find("[data-pieza=aptos-hoy]");
        var enlaces = panel.QuerySelectorAll("tbody a").Where(a => a.TextContent.Trim() == "Ver documentos por validar").ToList();
        enlaces.Should().ContainSingle().Which.GetAttribute("href").Should()
            .Be($"/inbound/validacion?centro={CentroId}&trabajador={bloqueado.TrabajadorId}");
        enlaces[0].GetAttribute("href").Should().NotContainAny("Bes", "4512");
        enlaces[0].GetAttribute("aria-label").Should().Be("Ver documentos por validar de Iván Bescós Lacasa");
    }

    [Fact]
    public async Task Con_la_validacion_desactivada_no_hay_enlace_a_los_documentos()
    {
        Preparar(aptos: [NoApto()], contratos: Contrato());
        ((IServiceCollection)Services).Configure<OpcionesValidacionInbound>(o => o.Habilitado = false);

        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

        cut.Find("[data-pieza=aptos-hoy]").TextContent.Should().Contain("Iván Bescós Lacasa").And.NotContain("Ver documentos por validar");
    }

    [Fact]
    public async Task Con_la_proyeccion_restringida_no_hay_enlace_a_los_documentos()
    {
        Preparar(aptos: [NoApto(conRequisito: false)], contratos: Contrato());

        var cut = await CargadaAsync(Render<FichaCentroInbound>(p => p.Add(c => c.CentroId, CentroId)));

        cut.Find("[data-pieza=aptos-hoy]").TextContent.Should().NotContain("Ver documentos por validar");
    }

    private PersonaEnCentroPorValidar Resolutor(IReadOnlyList<TrabajadorAptoHoy>? aptos) => new(_mediador, new AptosFalsos(aptos));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_persona_se_resuelve_por_identificadores_y_su_Empresa_entra_solo_si_bloquea(bool porSuEmpresa)
    {
        var fila = NoApto(porSuEmpresa: porSuEmpresa);
        Preparar(aptos: [fila], contratos: Contrato());

        var persona = await Resolutor([fila]).ResolverAsync(CentroId.ToString(), fila.TrabajadorId.ToString());

        persona!.Trabajador.Should().Be("Iván Bescós Lacasa");
        persona.Centro.Should().Be("Planta Zaragoza Norte");
        persona.Filtro.TrabajadorId.Should().Be(fila.TrabajadorId);
        persona.Filtro.ContratosDelCentro.Should().Equal(ContratoId);
        persona.Filtro.ContratosDeSuEmpresa.Should().HaveCount(porSuEmpresa ? 1 : 0);
        (persona.Empresa is not null).Should().Be(porSuEmpresa);
    }

    [Fact]
    public async Task Un_contrato_de_otra_Empresa_contratista_en_el_que_la_suya_participa_no_aporta_documentos_de_Empresa()
    {
        var fila = NoApto(porSuEmpresa: true);
        var deOtra = Contrato() with { Id = Guid.NewGuid(), EmpresaContratistaId = Guid.NewGuid() };
        Preparar(aptos: [fila], contratos: [Contrato(), deOtra]);

        var persona = await Resolutor([fila]).ResolverAsync(CentroId.ToString(), fila.TrabajadorId.ToString());

        deOtra.Participaciones.Should().Contain(p => p.EmpresaContratistaId == EmpresaId);
        persona!.Filtro.ContratosDeSuEmpresa.Should().Equal(ContratoId);
        persona.Filtro.ContratosDelCentro.Should().BeEquivalentTo([ContratoId, deOtra.Id], "los documentos del Trabajador sí cuentan en los dos");
    }

    [Theory]
    [InlineData("no-es-un-identificador", "propio")]
    [InlineData("ajeno", "propio")]
    [InlineData("propio", "ajeno")]
    [InlineData("propio", null)]
    [InlineData("restringida", "propio")]
    public async Task Un_identificador_ajeno_inventado_o_sin_proyeccion_completa_no_filtra_por_nadie(string centro, string? trabajador)
    {
        var fila = NoApto(conRequisito: centro != "restringida");
        Preparar(aptos: [fila], contratos: Contrato());

        var persona = await Resolutor([fila]).ResolverAsync(
            centro switch { "propio" or "restringida" => CentroId.ToString(), "ajeno" => Guid.NewGuid().ToString(), _ => centro },
            trabajador switch { "propio" => fila.TrabajadorId.ToString(), "ajeno" => Guid.NewGuid().ToString(), _ => trabajador });

        persona.Should().Be(PersonaEnCentro.Desconocida);
    }

    [Fact]
    public async Task Sin_lectura_de_Aptos_hoy_la_persona_no_se_resuelve()
    {
        Preparar(contratos: Contrato());

        var persona = await Resolutor(null).ResolverAsync(CentroId.ToString(), Guid.NewGuid().ToString());

        persona.Should().BeNull();
    }
}
