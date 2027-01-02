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
        // La pantalla abre en «Por gestionar»; aquí se mira la fila en cualquier estado, así que se pinta «Todos».
        cut.FindAll("[role=tab]")[1].Click();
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

    private static IElement CeldaVence(IRenderedComponent<Requerimientos> cut) => cut.Find("tbody tr td[data-celda=vence]");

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
        // Bajo el estado no hay textos de motivo ni vigencia: la vigencia va con la fecha, en «Vence».
        CeldaEstado(cut).QuerySelectorAll(".estado-fila-motivo, [data-vigencia]").Should().BeEmpty();
        // En lo que falta por subir solo va la fecha: «Vigente» parecería que ya está entregado.
        CeldaVence(cut).QuerySelectorAll("[data-vigencia]").Should().HaveCount(estado == EstadoRequerimientoTec.PendienteDeSubir ? 0 : 1);
    });

    [Theory]
    [InlineData(VigenciaRequerimientoTec.Vigente, "es-ES", "Validado", "Vigente", null)]
    [InlineData(VigenciaRequerimientoTec.Proximo, "es-ES", "Validado", "Por vencer", "exito")]
    [InlineData(VigenciaRequerimientoTec.Urgente, "es-ES", "Validado", "Por vencer", "exito")]
    [InlineData(VigenciaRequerimientoTec.Vencido, "es-ES", "Vencido", "Validado", "peligro")]
    [InlineData(VigenciaRequerimientoTec.VencidoEnTolerancia, "es-ES", "Vencido · en tolerancia", "Validado", "tolerancia")]
    [InlineData(VigenciaRequerimientoTec.SinVigencia, "es-ES", "Validado", "Sin vigencia", "advertencia")]
    [InlineData(VigenciaRequerimientoTec.Vigente, "ca-ES", "Validat", "Vigent", null)]
    [InlineData(VigenciaRequerimientoTec.Proximo, "ca-ES", "Validat", "Per vèncer", "exito")]
    [InlineData(VigenciaRequerimientoTec.Urgente, "ca-ES", "Validat", "Per vèncer", "exito")]
    [InlineData(VigenciaRequerimientoTec.Vencido, "ca-ES", "Vençut", "Validat", "peligro")]
    [InlineData(VigenciaRequerimientoTec.VencidoEnTolerancia, "ca-ES", "Vençut · en tolerància", "Validat", "tolerancia")]
    [InlineData(VigenciaRequerimientoTec.SinVigencia, "ca-ES", "Validat", "Sense vigència", "advertencia")]
    public void La_vigencia_acompaña_a_la_fecha_y_solo_la_proxima_tiene_segunda_pastilla(
        VigenciaRequerimientoTec vigencia, string cultura, string estado, string linea, string? tono) => EnCultura(cultura, () =>
    {
        var cut = Pantalla(Fila(vigencia: vigencia));

        DebePintar(CeldaEstado(cut), estado, tono);
        var avisos = CeldaEstado(cut).QuerySelectorAll("[data-por-vencer]");
        if (vigencia is VigenciaRequerimientoTec.Proximo or VigenciaRequerimientoTec.Urgente)
        {
            var aviso = avisos.Should().ContainSingle().Which;
            aviso.TextContent.Trim().Should().Be(linea);
            aviso.ClassList.Should().Contain("badge-advertencia");
        }
        else
        {
            avisos.Should().BeEmpty();
        }
        CeldaVence(cut).QuerySelector("[data-vigencia]")!.TextContent.Trim().Should().Be(linea);
    });

    [Theory]
    [InlineData("es-ES", "Vigente · 2 vigencias")]
    [InlineData("ca-ES", "Vigent · 2 vigències")]
    public void La_fecha_de_fin_acompaña_a_la_vigencia_y_sale_una_sola_vez(string cultura, string linea) => EnCultura(cultura, () =>
    {
        var cut = Pantalla(Fila(hasta: new DateOnly(2027, 3, 4)));

        CeldaVence(cut).TextContent.Should().Contain("04/03/2027");
        CeldaVence(cut).QuerySelectorAll("[data-vigencia]").Should().ContainSingle().Which.TextContent.Trim().Should().Be(linea);
    });

    [Fact]
    public void Lo_que_no_esta_subido_ni_tiene_fecha_no_dice_que_carezca_de_vigencia()
    {
        var cut = Pantalla(Fila(EstadoRequerimientoTec.PendienteDeSubir, VigenciaRequerimientoTec.SinVigencia));

        CeldaVence(cut).TextContent.Trim().Should().Be("—");
        cut.FindAll("tbody [data-vigencia]").Should().BeEmpty();
    }

    [Fact]
    public void Un_pendiente_de_subir_con_el_documento_vencido_sigue_pendiente_y_dice_que_vencio()
    {
        var cut = Pantalla(Fila(EstadoRequerimientoTec.PendienteDeSubir, VigenciaRequerimientoTec.Vencido, hasta: new DateOnly(2026, 3, 4)));

        DebePintar(CeldaEstado(cut), "Pendiente de subir", "advertencia");
        CeldaVence(cut).TextContent.Should().Contain("04/03/2026");
        CeldaVence(cut).QuerySelector("[data-vigencia]")!.TextContent.Trim().Should().Be("Vencido · 2 vigencias");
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
        cut.Find("tbody tr td.req-accion button").TextContent.Trim().Should().Be("Gestionar");
    }

    [Fact]
    public void Pulsar_Gestionar_para_subir_no_abre_ademas_el_detalle()
    {
        var fila = Fila(EstadoRequerimientoTec.PendienteDeSubir, VigenciaRequerimientoTec.SinVigencia) with { Accion = AccionRequerimientoTec.Subir, AdmiteSubida = true };
        var cut = Pantalla(fila);

        // La fila no lleva manejador de Blazor: el clic de fila lo pone atajos-lista.js, que ignora los botones.
        cut.Find("tbody tr").Attributes.Should().NotContain(a => a.Name.StartsWith("blazor:onclick"));
        cut.Find("tbody .req-accion button").Click();

        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith($"/inbound/requerimientos?gestionar={fila.Id}");
        cut.WaitForAssertion(() => cut.Find(".sub-gestion .sub-zona").Should().NotBeNull());
        cut.FindAll("[role=dialog]").Should().BeEmpty("Gestionar navega a la subida; no abre el detalle");
    }

    [Theory]
    [InlineData(0, "Vence hoy")]
    [InlineData(1, "Vence mañana")]
    [InlineData(12, "Vence en 12 días")]
    public void La_fecha_proxima_cuenta_dias_y_la_ficha_omite_una_sola_vigencia(int dias, string esperado)
    {
        using var reloj = RelojDePrueba.FijarDia();
        var hasta = CaeManager.Domain.Common.DiaDeNegocio.Hoy().AddDays(dias);
        var cut = Pantalla(Fila(vigencia: VigenciaRequerimientoTec.Proximo, hasta: hasta) with { Vigencias = 1 });
        CeldaVence(cut).QuerySelector("[data-vigencia]")!.TextContent.Trim().Should().Be(esperado);
        cut.Find("tbody .req-nombre").Click();
        cut.Find("[role=dialog] .seccion-lectura").TextContent.Should().Contain("hasta").And.NotContain("1 vigencias");
    }

    [Fact]
    public void Pulsar_la_fila_abre_el_detalle_con_validacion_y_aviso_de_vigencia()
    {
        var cut = Pantalla(Fila(vigencia: VigenciaRequerimientoTec.Proximo, hasta: new DateOnly(2027, 3, 4)));

        cut.Find("tbody tr.fila-pulsable .nombre-abre-vista-rapida").Click();

        var seccion = cut.Find("[role=dialog] .seccion-lectura");
        seccion.QuerySelectorAll(".estado-fila").Should().ContainSingle();
        seccion.QuerySelector(".badge-exito")!.TextContent.Trim().Should().Be("Validado");
        seccion.QuerySelector(".badge-advertencia")!.TextContent.Trim().Should().Be("Por vencer");
        seccion.TextContent.Should().Contain("hasta 04/03/2027 · 2 vigencias")
            .And.Contain(Cliente).And.Contain("Luis Gómez Ara").And.Contain("Planta Zaragoza Norte");
    }

    [Theory]
    [InlineData(EstadoRequerimientoTec.Rechazado, "es-ES", "Documento ilegible")]
    [InlineData(EstadoRequerimientoTec.Incompleto, "es-ES", "Documento ilegible")]
    [InlineData(EstadoRequerimientoTec.Rechazado, "ca-ES", "Documento ilegible")]
    [InlineData(EstadoRequerimientoTec.Incompleto, "ca-ES", "Documento ilegible")]
    public void El_motivo_de_rechazo_no_va_en_la_fila_y_se_lee_en_la_ficha(
        EstadoRequerimientoTec estado, string cultura, string motivo) => EnCultura(cultura, () =>
        {
            var cut = Pantalla(Fila(estado, motivo: motivo));

            cut.Find("tbody").TextContent.Should().NotContain(motivo);
            cut.FindAll("tbody .req-motivo").Should().BeEmpty();
            cut.Find("tbody .req-nombre").Click();
            cut.Find("[role=dialog]").TextContent.Should().Contain(motivo);
        });
    [Fact]
    public void Un_estado_que_no_es_de_devolucion_no_enseña_el_motivo_que_traiga_la_fila()
    {
        var cut = Pantalla(Fila(EstadoRequerimientoTec.PendienteDeValidar, motivo: "Documento ilegible"));

        cut.Find("tbody").TextContent.Should().NotContain("Documento ilegible");
        CeldaEstado(cut).QuerySelectorAll(".req-motivo").Should().BeEmpty();
    }

    [Theory]
    [InlineData("es-ES", "Estado del otro documento · Rechazado")]
    [InlineData("ca-ES", "Estat de l’altre document · Rebutjat")]
    public void El_estado_del_otro_documento_va_una_sola_vez_y_su_motivo_en_la_ficha(
        string cultura, string rotulo) => EnCultura(cultura, () =>
        {
            var cut = Pantalla(Fila(sustituta: new SustitutaTec(EstadoRequerimientoTec.Rechazado, Motivo: "Falta la firma.")));

            CeldaEstado(cut).QuerySelectorAll("[data-sustituta]").Should().ContainSingle().Which.TextContent.Should().Be(rotulo);
            cut.Find("tbody").TextContent.Should().NotContain("Falta la firma.");
            cut.Find("tbody .req-nombre").Click();
            cut.Find("[role=dialog]").TextContent.Should().Contain("Falta la firma.");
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
    public void Un_Validado_al_que_le_falta_el_tipo_para_sustituirlo_no_se_pinta_como_correcto_y_lo_dice_la_ficha()
    {
        var cut = Pantalla(Fila(problema: ProblemaTipoPropioTec.Falta));

        DebePintar(CeldaEstado(cut), "Validado", "exito");
        cut.FindAll("tbody [data-problema-tipo]").Should().BeEmpty();
        cut.Find("tbody .req-nombre").Click();
        cut.Find("[role=dialog] [data-problema-tipo]").TextContent.Should().Contain("Aptitud médica");
    }

    [Theory]
    [InlineData(VigenciaRequerimientoTec.Vigente, "", "Vence: 04/03/2027")]
    [InlineData(VigenciaRequerimientoTec.Vencido, "Vencido", "Vencido · hasta 04/03/2027")]
    public void Un_documento_pendiente_de_subir_no_se_rotula_vigente(VigenciaRequerimientoTec vigencia, string enLaLista, string enLaFicha)
    {
        var cut = Pantalla(Fila(EstadoRequerimientoTec.PendienteDeSubir, vigencia, hasta: new DateOnly(2027, 3, 4)));

        var vence = cut.Find("tbody td[data-celda=vence]");
        vence.TextContent.Should().Contain("04/03/2027");
        (vence.QuerySelector("[data-vigencia]")?.TextContent ?? string.Empty).Should().StartWith(enLaLista).And.NotContain("Vigente");
        cut.Find("tbody .req-nombre").Click();
        cut.Find("[role=dialog]").TextContent.Should().Contain(enLaFicha).And.NotContain("Vigente ·");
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
        cut.FindAll("tbody [data-otro-vigente]").Should().BeEmpty();
        cut.Find("tbody .req-nombre").Click();
        cut.FindAll("[role=dialog] [data-otro-vigente]").Should().ContainSingle();
    }
}
