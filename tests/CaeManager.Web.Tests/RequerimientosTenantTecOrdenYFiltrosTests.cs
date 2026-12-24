using Bunit;
using CaeManager.Web.Features.Inbound.TenantTec.Pages;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>Requerimientos del Tenant TEC: lo urgente sale antes y los filtros siguen puestos al cambiar de Cliente.</summary>
public sealed class RequerimientosTenantTecOrdenYFiltrosTests : BunitContext
{
    private const string ClienteUno = "Cliente Uno S.A.";
    private const string ClienteDos = "Cliente Dos S.A.";

    public RequerimientosTenantTecOrdenYFiltrosTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        Services.AddScoped<IAvisoContratoTenantTec, AvisoContratoTenantTecSinBackend>();
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();
    }

    private sealed class Lista(IReadOnlyList<RequerimientoTec> filas) : IRequerimientosTenantTec
    {
        public bool Disponible => true;

        public Task<IReadOnlyList<RequerimientoTec>> ListarAsync(bool refresco = false, CancellationToken ct = default) => Task.FromResult(filas);
    }

    private static RequerimientoTec Fila(string nombre, EstadoRequerimientoTec estado,
        VigenciaRequerimientoTec vigencia = VigenciaRequerimientoTec.SinVigencia, DateOnly? hasta = null, string cliente = ClienteUno) => new(
        Guid.NewGuid(), cliente, nombre, "Contratista Uno S.L.", null, EntidadRequerimientoTec.Trabajador,
        "Ana Pérez", null, "Centro Uno", estado, vigencia, hasta, hasta is null ? 0 : 1, null, null, null,
        AccionRequerimientoTec.Ninguna, AdmiteSubida: false, HayDocumento: hasta is not null, EsAptitudMedica: false, [], [], [],
        Entrega: EstadoEntregaTec.LecturaVigente);

    private IRenderedComponent<Requerimientos> Pintar(params RequerimientoTec[] filas)
    {
        Services.AddScoped<IRequerimientosTenantTec>(_ => new Lista(filas));
        return Render<Requerimientos>();
    }

    private static IEnumerable<string> Nombres(IRenderedComponent<Requerimientos> cut) =>
        cut.FindAll("tbody .req-nombre").Select(b => b.TextContent.Trim());

    [Fact]
    public void Lo_urgente_sale_antes_y_el_nombre_solo_desempata()
    {
        // Los nombres van en el orden contrario al esperado: el alfabético daría la lista al revés.
        var cut = Pintar(
            Fila("A vigente", EstadoRequerimientoTec.Validado, VigenciaRequerimientoTec.Vigente, new DateOnly(2027, 1, 1)),
            Fila("B a validar", EstadoRequerimientoTec.PendienteDeValidar),
            Fila("C por subir", EstadoRequerimientoTec.PendienteDeSubir),
            Fila("D vence en marzo", EstadoRequerimientoTec.Validado, VigenciaRequerimientoTec.Proximo, new DateOnly(2027, 3, 1)),
            Fila("E vence en enero", EstadoRequerimientoTec.Validado, VigenciaRequerimientoTec.Urgente, new DateOnly(2027, 1, 10)),
            Fila("F vencido en tolerancia", EstadoRequerimientoTec.Validado, VigenciaRequerimientoTec.VencidoEnTolerancia, new DateOnly(2026, 12, 20)),
            Fila("G vencido", EstadoRequerimientoTec.Validado, VigenciaRequerimientoTec.Vencido, new DateOnly(2026, 11, 1)),
            Fila("H para el pago", EstadoRequerimientoTec.Validado, VigenciaRequerimientoTec.Vigente, new DateOnly(2027, 9, 1)) with
            { RevisionParaElPago = EstadoRequerimientoTec.Incompleto },
            Fila("I sustituto rechazado", EstadoRequerimientoTec.Validado, VigenciaRequerimientoTec.Vigente, new DateOnly(2027, 8, 1)) with
            { Sustituta = new SustitutaTec(EstadoRequerimientoTec.Rechazado) },
            Fila("J incompleto", EstadoRequerimientoTec.Incompleto),
            Fila("K rechazado", EstadoRequerimientoTec.Rechazado));

        Nombres(cut).Should().Equal(
            "H para el pago", "I sustituto rechazado", "J incompleto", "K rechazado",
            "G vencido", "F vencido en tolerancia",
            "E vence en enero", "D vence en marzo",
            "C por subir",
            "A vigente", "B a validar");
    }

    [Fact]
    public async Task Al_cambiar_de_Cliente_los_filtros_siguen_puestos_y_a_la_vista()
    {
        var cut = Pintar(
            Fila("Formación uno", EstadoRequerimientoTec.PendienteDeSubir),
            Fila("Seguro uno", EstadoRequerimientoTec.PendienteDeSubir),
            Fila("Formación dos", EstadoRequerimientoTec.PendienteDeSubir, cliente: ClienteDos),
            Fila("Formación dos validada", EstadoRequerimientoTec.Validado, cliente: ClienteDos),
            Fila("Seguro dos", EstadoRequerimientoTec.PendienteDeSubir, cliente: ClienteDos));
        AbrirPestana(cut, ClienteUno);
        // El buscador avisa con retardo: se espera a que la lista se filtre.
        await cut.Find("[data-filtro-pantalla]").InputAsync(new ChangeEventArgs { Value = "Formación" });
        cut.Find("[data-estado=PendienteDeSubir]").Click();
        Nombres(cut).Should().Equal("Formación uno");

        AbrirPestana(cut, ClienteDos);

        Nombres(cut).Should().Equal("Formación dos");
        // El campo no vuelve a pintar lo tecleado (CampoTexto): la búsqueda puesta se ve en su chip.
        cut.Markup.Should().Contain("Búsqueda: Formación");
        cut.Find("[data-estado=PendienteDeSubir]").GetAttribute("aria-pressed").Should().Be("true");
        cut.Find(".limpiar-filtros-barra").Click();
        Nombres(cut).Should().HaveCount(3, "los filtros se quitan a mano");
    }

    private static void AbrirPestana(IRenderedComponent<Requerimientos> cut, string cliente)
    {
        cut.FindAll("[role=tab]").Single(t => t.TextContent.Contains(cliente)).Click();
        cut.Find("[role=tab][aria-selected=true]").TextContent.Should().Contain(cliente);
    }
}
