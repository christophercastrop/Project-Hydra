using System.Globalization;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.TenantTec.Pages;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Components;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Columna «Estado» de Requerimientos (Empresa contratista) con EstadoFila: un solo estado por fila, pastilla de color para lo que
/// no es «correcto», punto y texto gris para lo que no pide nada, y la vigencia y el motivo como sublíneas. Datos ficticios.
/// </summary>
public sealed class RequerimientosTenantTecEstadoFilaTests : BunitContext
{
    private const string Cliente = "Logística Delta Sur S.A.";

    public RequerimientosTenantTecEstadoFilaTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();
        Services.AddScoped<IAvisoContratoTenantTec, AvisoContratoTenantTecSinBackend>();
    }

    private sealed class RequerimientosFijos(IReadOnlyList<RequerimientoTec> filas) : IRequerimientosTenantTec
    {
        public bool Disponible => true;

        public Task<IReadOnlyList<RequerimientoTec>> ListarAsync(bool refresco = false, CancellationToken ct = default) =>
            Task.FromResult(filas);
    }

    private static RequerimientoTec Fila(
        EstadoRequerimientoTec estado = EstadoRequerimientoTec.Validado,
        VigenciaRequerimientoTec vigencia = VigenciaRequerimientoTec.Vigente,
        string? motivo = null, DateOnly? hasta = null, SustitutaTec? sustituta = null, EstadoRequerimientoTec? revision = null,
        ProblemaTipoPropioTec? problema = null, bool otroVigente = false, string nombre = "Aptitud médica") =>
        new(Guid.NewGuid(), Cliente, nombre, "Montajes Moncayo S.L.", "Contratista", EntidadRequerimientoTec.Trabajador, "Luis Gómez Ara",
            null, "Planta Zaragoza Norte", estado, vigencia, hasta, 2, motivo, null, null, AccionRequerimientoTec.Ninguna, false,
            false, false, [], [new NivelRequerimientoTec("Legal")], [], Entrega: EstadoEntregaTec.LecturaVigente,
            Sustituta: sustituta, RevisionParaElPago: revision, OtroOriginalVigente: otroVigente, ProblemaTipo: problema);

    private IRenderedComponent<Requerimientos> Pantalla(params RequerimientoTec[] filas)
    {
        Services.AddSingleton<IRequerimientosTenantTec>(new RequerimientosFijos(filas));
        var cut = Render<Requerimientos>();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(filas.Length));
        return cut;
    }

    private static void EnCultura(string cultura, Action prueba)
    {
        var (antes, antesUi) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
        try
        {
            prueba();
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (antes, antesUi);
        }
    }

    private static IElement CeldaEstado(IRenderedComponent<Requerimientos> cut) =>
        cut.Find("tbody tr").QuerySelectorAll("td.col-estado").Should().ContainSingle("cada fila tiene un solo estado").Subject;

    private static void DebePintar(IElement celda, string rotulo, string? tono)
    {
        celda.QuerySelectorAll(".estado-fila").Should().HaveCount(1);
        if (tono is null)
        {
            celda.QuerySelector("[data-pieza=estado-correcto]")!.TextContent.Trim().Should().Be(rotulo);
            celda.QuerySelectorAll("[data-pieza=pastilla]").Should().BeEmpty("lo que no pide nada va sin pastilla");
        }
        else
        {
            celda.QuerySelectorAll("[data-pieza=estado-correcto]").Should().BeEmpty();
            var pastilla = celda.QuerySelector("[data-pieza=pastilla]")!;
            pastilla.TextContent.Trim().Should().Be(rotulo);
            pastilla.ClassList.Should().Contain($"badge-{tono}");
        }
    }

    [Theory]
    [InlineData(EstadoRequerimientoTec.Rechazado, "es-ES", "Rechazado", "peligro")]
    [InlineData(EstadoRequerimientoTec.PendienteDeSubir, "es-ES", "Pendiente de subir", "advertencia")]
    [InlineData(EstadoRequerimientoTec.Incompleto, "es-ES", "Incompleto", "advertencia")]
    [InlineData(EstadoRequerimientoTec.PendienteDeValidar, "es-ES", "Pendiente de validar", "info")]
    [InlineData(EstadoRequerimientoTec.Guardado, "es-ES", "Guardado", "advertencia")]
    [InlineData(EstadoRequerimientoTec.Validado, "es-ES", "Validado", null)]
    [InlineData(EstadoRequerimientoTec.Rechazado, "ca-ES", "Rebutjat", "peligro")]
    [InlineData(EstadoRequerimientoTec.PendienteDeSubir, "ca-ES", "Pendent de pujar", "advertencia")]
    [InlineData(EstadoRequerimientoTec.Incompleto, "ca-ES", "Incomplet", "advertencia")]
    [InlineData(EstadoRequerimientoTec.PendienteDeValidar, "ca-ES", "Pendent de validar", "info")]
    [InlineData(EstadoRequerimientoTec.Guardado, "ca-ES", "Desat", "advertencia")]
    [InlineData(EstadoRequerimientoTec.Validado, "ca-ES", "Validat", null)]
    public void Cada_estado_sale_con_EstadoFila_en_la_columna_de_estado_con_su_tono(
        EstadoRequerimientoTec estado, string cultura, string rotulo, string? tono) => EnCultura(cultura, () =>
    {
        var cut = Pantalla(Fila(estado));

        DebePintar(CeldaEstado(cut), rotulo, tono);
        // La fila no trae motivo ni sustituta: bajo el estado solo cabe la línea de vigencia, en cualquier estado.
        CeldaEstado(cut).QuerySelectorAll(".estado-fila-motivo > *").Should().ContainSingle()
            .Which.HasAttribute("data-vigencia").Should().BeTrue();
    });

    [Theory]
    [InlineData(VigenciaRequerimientoTec.Vigente, "es-ES", "Validado", "Vigente", null)]
    [InlineData(VigenciaRequerimientoTec.Proximo, "es-ES", "Validado", "Por vencer", "advertencia")]
    [InlineData(VigenciaRequerimientoTec.Urgente, "es-ES", "Validado", "Por vencer", "peligro")]
    [InlineData(VigenciaRequerimientoTec.Vencido, "es-ES", "Vencido", "Validado", "peligro")]
    [InlineData(VigenciaRequerimientoTec.VencidoEnTolerancia, "es-ES", "Vencido · en tolerancia", "Validado", "tolerancia")]
    [InlineData(VigenciaRequerimientoTec.SinVigencia, "es-ES", "Validado", "Sin vigencia", "advertencia")]
    [InlineData(VigenciaRequerimientoTec.Vigente, "ca-ES", "Validat", "Vigent", null)]
    [InlineData(VigenciaRequerimientoTec.Proximo, "ca-ES", "Validat", "Per vèncer", "advertencia")]
    [InlineData(VigenciaRequerimientoTec.Urgente, "ca-ES", "Validat", "Per vèncer", "peligro")]
    [InlineData(VigenciaRequerimientoTec.Vencido, "ca-ES", "Vençut", "Validat", "peligro")]
    [InlineData(VigenciaRequerimientoTec.VencidoEnTolerancia, "ca-ES", "Vençut · en tolerància", "Validat", "tolerancia")]
    [InlineData(VigenciaRequerimientoTec.SinVigencia, "ca-ES", "Validat", "Sense vigència", "advertencia")]
    public void La_vigencia_va_bajo_el_estado_y_tiñe_el_Validado_que_pide_atencion(
        VigenciaRequerimientoTec vigencia, string cultura, string estado, string linea, string? tono) => EnCultura(cultura, () =>
    {
        var cut = Pantalla(Fila(vigencia: vigencia));

        DebePintar(CeldaEstado(cut), estado, tono);
        CeldaEstado(cut).QuerySelector("[data-vigencia]")!.TextContent.Trim().Should().Be(linea);
    });

    [Theory]
    [InlineData("es-ES", "Vigente · hasta 04/03/2027 · 2 vigencias")]
    [InlineData("ca-ES", "Vigent · fins al 04/03/2027 · 2 vigències")]
    public void La_fecha_de_fin_acompaña_a_la_vigencia_y_sale_una_sola_vez(string cultura, string linea) => EnCultura(cultura, () =>
    {
        var cut = Pantalla(Fila(hasta: new DateOnly(2027, 3, 4)));

        CeldaEstado(cut).QuerySelector("[data-vigencia]")!.TextContent.Trim().Should().Be(linea);
        CeldaEstado(cut).QuerySelectorAll("[data-vigencia]").Should().ContainSingle();
    });

    [Fact]
    public void Lo_que_no_esta_subido_ni_tiene_fecha_no_dice_que_carezca_de_vigencia()
    {
        var cut = Pantalla(Fila(EstadoRequerimientoTec.PendienteDeSubir, VigenciaRequerimientoTec.SinVigencia));

        CeldaEstado(cut).QuerySelectorAll(".estado-fila-motivo").Should().BeEmpty();
    }

    [Fact]
    public void Un_pendiente_de_subir_con_el_documento_vencido_sigue_pendiente_y_dice_que_vencio()
    {
        var cut = Pantalla(Fila(EstadoRequerimientoTec.PendienteDeSubir, VigenciaRequerimientoTec.Vencido, hasta: new DateOnly(2026, 3, 4)));

        DebePintar(CeldaEstado(cut), "Pendiente de subir", "advertencia");
        CeldaEstado(cut).QuerySelector("[data-vigencia]")!.TextContent.Trim().Should().Be("Vencido · hasta 04/03/2026 · 2 vigencias");
    }

    [Theory]
    [InlineData("es-ES", "Vigencia: Por vencer", "Quitar el filtro de Vigencia")]
    [InlineData("ca-ES", "Vigència: Per vèncer", "Treu el filtre: Vigència")]
    public void Un_filtro_activo_sale_como_chip_y_su_boton_lo_quita(string cultura, string chip, string quitar) => EnCultura(cultura, () =>
    {
        var cut = Pantalla(Fila(), Fila(vigencia: VigenciaRequerimientoTec.Proximo), Fila(vigencia: VigenciaRequerimientoTec.Urgente));
        var pastilla = cut.FindComponents<PastillaFiltro>()[3];

        cut.InvokeAsync(() => pastilla.Instance.ValorChanged.InvokeAsync(nameof(VigenciaRequerimientoTec.Proximo)));

        cut.FindAll("tbody tr").Should().HaveCount(2, "«Por vencer» reúne los dos valores que se rotulan así");
        cut.Find(".chip-filtro").TextContent.Trim().Should().Be(chip);
        cut.Find(".chip-filtro-quitar").GetAttribute("aria-label").Should().Be(quitar);

        cut.Find(".chip-filtro-quitar").Click();

        cut.FindAll("tbody tr").Should().HaveCount(3);
        cut.FindAll(".chip-filtro").Should().BeEmpty();
    });

    [Fact]
    public void El_filtro_de_vigencia_no_repite_rotulos()
    {
        var cut = Pantalla(Fila());
        var opciones = cut.FindComponents<PastillaFiltro>()[3].Instance.Opciones;

        opciones.Select(o => o.Texto).Should().OnlyHaveUniqueItems().And.ContainSingle(t => t == "Por vencer");
    }

    [Fact]
    public void La_franja_cuenta_y_filtra_como_Vencido_lo_que_la_fila_rotula_Vencido()
    {
        var cut = Pantalla(Fila(), Fila(vigencia: VigenciaRequerimientoTec.Vencido), Fila(vigencia: VigenciaRequerimientoTec.VencidoEnTolerancia));

        cut.Find("[data-estado=Vencido]").Click();
        cut.FindAll("tbody tr").Should().HaveCount(2);

        cut.Find("[data-estado=Vencido]").Click();
        cut.Find("[data-estado=Validado]").Click();

        cut.FindAll("tbody tr").Should().ContainSingle();
        CeldaEstado(cut).TextContent.Should().NotContain("Vencido");
    }

    // En móvil la fila se recoloca como ficha (ListasInboundEnMovilCssTests): el CSS se apoya en estas clases.
    [Fact]
    public void La_fila_marca_la_tabla_y_la_celda_de_la_accion_para_recolocarlas_en_movil()
    {
        var fila = Fila(EstadoRequerimientoTec.PendienteDeSubir, VigenciaRequerimientoTec.SinVigencia) with { Accion = AccionRequerimientoTec.Subir, AdmiteSubida = true };
        var cut = Pantalla(fila);

        cut.Find("table").ClassList.Should().Contain("req-tabla");
        cut.Find("tbody tr td.req-accion button").TextContent.Trim().Should().Be("Subir documento");
    }

    [Fact]
    public void Pulsar_Subir_no_abre_ademas_el_detalle()
    {
        var fila = Fila(EstadoRequerimientoTec.PendienteDeSubir, VigenciaRequerimientoTec.SinVigencia) with { Accion = AccionRequerimientoTec.Subir, AdmiteSubida = true };
        var cut = Pantalla(fila);

        // La fila no lleva manejador de Blazor: el clic de fila lo pone atajos-lista.js, que ignora los botones.
        cut.Find("tbody tr").Attributes.Should().NotContain(a => a.Name.StartsWith("blazor:onclick"));
        cut.Find("tbody .req-accion button").Click();

        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith($"/inbound/requerimientos/{fila.Id}/subir");
        cut.FindAll("[role=dialog]").Should().BeEmpty("Subir navega a la subida; no abre el detalle");
    }

    [Fact]
    public void Pulsar_la_fila_abre_el_detalle_con_el_mismo_estado_unico_en_modo_lectura()
    {
        var cut = Pantalla(Fila(vigencia: VigenciaRequerimientoTec.Proximo, hasta: new DateOnly(2027, 3, 4)));

        cut.Find("tbody tr.fila-pulsable .nombre-abre-vista-rapida").Click();

        var seccion = cut.Find("[role=dialog] .seccion-lectura");
        seccion.QuerySelectorAll(".estado-fila").Should().ContainSingle();
        seccion.TextContent.Should().Contain("Validado").And.Contain("Por vencer · hasta 04/03/2027")
            .And.Contain(Cliente).And.Contain("Luis Gómez Ara").And.Contain("Planta Zaragoza Norte");
    }

    [Theory]
    [InlineData(EstadoRequerimientoTec.Rechazado, "es-ES", "Motivo: Documento ilegible")]
    [InlineData(EstadoRequerimientoTec.Incompleto, "es-ES", "Motivo: Documento ilegible")]
    [InlineData(EstadoRequerimientoTec.Rechazado, "ca-ES", "Motiu: Documento ilegible")]
    [InlineData(EstadoRequerimientoTec.Incompleto, "ca-ES", "Motiu: Documento ilegible")]
    public void El_motivo_de_rechazo_va_bajo_el_estado_y_no_se_repite_en_otra_columna(
        EstadoRequerimientoTec estado, string cultura, string motivo) => EnCultura(cultura, () =>
    {
        var cut = Pantalla(Fila(estado, motivo: "Documento ilegible"));

        CeldaEstado(cut).QuerySelector(".estado-fila-motivo .req-motivo")!.TextContent.Should().Be(motivo);
        cut.FindAll(".req-motivo").Should().ContainSingle();
        cut.Find("tbody tr").QuerySelectorAll("td")[0].TextContent.Should().NotContain("Documento ilegible");
    });

    [Fact]
    public void Un_estado_que_no_es_de_devolucion_no_enseña_el_motivo_que_traiga_la_fila()
    {
        var cut = Pantalla(Fila(EstadoRequerimientoTec.PendienteDeValidar, motivo: "Documento ilegible"));

        cut.Find("tbody").TextContent.Should().NotContain("Documento ilegible");
        CeldaEstado(cut).QuerySelectorAll(".req-motivo").Should().BeEmpty();
    }

    [Theory]
    [InlineData("es-ES", "Estado del otro documento · Rechazado", "Motivo: Falta la firma.")]
    [InlineData("ca-ES", "Estat de l’altre document · Rebutjat", "Motiu: Falta la firma.")]
    public void El_otro_documento_y_su_motivo_van_en_el_motivo_del_estado_una_sola_vez(
        string cultura, string rotulo, string motivo) => EnCultura(cultura, () =>
    {
        var cut = Pantalla(Fila(sustituta: new SustitutaTec(EstadoRequerimientoTec.Rechazado, Motivo: "Falta la firma.")));

        var sublinea = CeldaEstado(cut).QuerySelector(".estado-fila-motivo")!;
        sublinea.QuerySelector("[data-sustituta]")!.TextContent.Should().Be(rotulo);
        sublinea.QuerySelector(".req-motivo")!.TextContent.Should().Be(motivo);
        cut.FindAll("tbody [data-sustituta]").Should().ContainSingle();
        cut.FindAll("tbody .req-motivo").Should().ContainSingle();
    });

    [Theory]
    [InlineData(EstadoRequerimientoTec.Rechazado)]
    [InlineData(EstadoRequerimientoTec.Incompleto)]
    public void Un_Validado_con_el_otro_documento_devuelto_no_se_pinta_como_correcto(EstadoRequerimientoTec otro)
    {
        var cut = Pantalla(Fila(sustituta: new SustitutaTec(otro)));

        DebePintar(CeldaEstado(cut), "Validado", "exito");
    }

    [Theory]
    [InlineData(EstadoRequerimientoTec.PendienteDeValidar)]
    [InlineData(EstadoRequerimientoTec.Guardado)]
    public void Un_Validado_con_el_otro_documento_a_la_espera_sigue_sin_pastilla(EstadoRequerimientoTec otro)
    {
        var cut = Pantalla(Fila(sustituta: new SustitutaTec(otro)));

        DebePintar(CeldaEstado(cut), "Validado", null);
    }

    [Fact]
    public void Un_Validado_con_revision_para_el_pago_no_se_pinta_como_correcto_y_la_conserva()
    {
        var cut = Pantalla(Fila(revision: EstadoRequerimientoTec.Incompleto));

        DebePintar(CeldaEstado(cut), "Validado", "exito");
        CeldaEstado(cut).QuerySelector("[data-revision-pago]")!.TextContent.Should().Be("Revisión para el pago: Incompleto");
    }

    [Fact]
    public void Un_Validado_al_que_le_falta_el_tipo_para_sustituirlo_no_se_pinta_como_correcto_y_lo_dice()
    {
        var cut = Pantalla(Fila(problema: ProblemaTipoPropioTec.Falta));

        DebePintar(CeldaEstado(cut), "Validado", "exito");
        CeldaEstado(cut).QuerySelector("[data-problema-tipo]")!.TextContent.Should().Contain("Aptitud médica");
    }

    [Fact]
    public void La_columna_de_estado_es_una_y_el_resto_de_la_fila_se_conserva()
    {
        var cut = Pantalla(Fila(otroVigente: true) with
        {
            Niveles = [new NivelRequerimientoTec("Legal"), new NivelRequerimientoTec("Riesgo")],
            Falta = "Firma del Trabajador",
        });

        cut.FindAll("thead th.col-estado").Select(t => t.TextContent.Trim()).Should().Equal("Estado");
        // Los recorridos E2E localizan el rótulo del estado por aquí, sin depender del texto ni de la posición.
        cut.FindAll("tbody td[data-celda=estado] [data-pieza]").Select(p => p.TextContent.Trim()).Should().Equal("Validado");
        var primera = cut.Find("tbody tr").QuerySelectorAll("td")[0].TextContent;
        primera.Should().Contain("Cubre 2 niveles: Legal, Riesgo").And.Contain("Falta: Firma del Trabajador");
        CeldaEstado(cut).QuerySelectorAll("[data-otro-vigente]").Should().ContainSingle();
    }
}
