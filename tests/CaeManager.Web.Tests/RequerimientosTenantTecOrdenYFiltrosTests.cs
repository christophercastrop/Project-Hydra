using Bunit;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.TenantTec.Pages;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>Requerimientos del Tenant TEC: una sola lista «Por gestionar» con todos los Clientes empresariales, lo urgente antes y los filtros puestos hasta que se quitan a mano.</summary>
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
        VigenciaRequerimientoTec vigencia = VigenciaRequerimientoTec.SinVigencia, DateOnly? hasta = null, string cliente = ClienteUno,
        AccionRequerimientoTec accion = AccionRequerimientoTec.Ninguna) => new(
        Guid.NewGuid(), cliente, nombre, "Contratista Uno S.L.", null, EntidadRequerimientoTec.Trabajador,
        "Ana Pérez", null, "Centro Uno", estado, vigencia, hasta, hasta is null ? 0 : 1, null, null, null,
        accion, AdmiteSubida: accion == AccionRequerimientoTec.Subir, HayDocumento: hasta is not null, EsAptitudMedica: false, [], [], [],
        Entrega: EstadoEntregaTec.LecturaVigente);

    private IRenderedComponent<Requerimientos> Pintar(params RequerimientoTec[] filas)
    {
        Services.AddScoped<IRequerimientosTenantTec>(_ => new Lista(filas));
        return Render<Requerimientos>();
    }

    private static IEnumerable<string> Nombres(IRenderedComponent<Requerimientos> cut) =>
        cut.FindAll("tbody .req-nombre").Select(b => b.TextContent.Trim());

    private static RequerimientoTec[] Todas() =>
    [
        // Los nombres van en el orden contrario al esperado: el alfabético daría la lista al revés.
        Fila("A vigente", EstadoRequerimientoTec.Validado, VigenciaRequerimientoTec.Vigente, new DateOnly(2027, 1, 1)),
        Fila("B a validar", EstadoRequerimientoTec.PendienteDeValidar),
        Fila("C por subir", EstadoRequerimientoTec.PendienteDeSubir),
        Fila("D vence en marzo", EstadoRequerimientoTec.Validado, VigenciaRequerimientoTec.Proximo, new DateOnly(2027, 3, 1), ClienteDos),
        Fila("E vence en enero", EstadoRequerimientoTec.Validado, VigenciaRequerimientoTec.Urgente, new DateOnly(2027, 1, 10)),
        Fila("F vencido en tolerancia", EstadoRequerimientoTec.Validado, VigenciaRequerimientoTec.VencidoEnTolerancia, new DateOnly(2026, 12, 20)),
        Fila("G vencido", EstadoRequerimientoTec.Validado, VigenciaRequerimientoTec.Vencido, new DateOnly(2026, 11, 1), ClienteDos),
        Fila("H para el pago", EstadoRequerimientoTec.Validado, VigenciaRequerimientoTec.Vigente, new DateOnly(2027, 9, 1)) with
        { RevisionParaElPago = EstadoRequerimientoTec.Incompleto },
        Fila("I sustituto rechazado", EstadoRequerimientoTec.Validado, VigenciaRequerimientoTec.Vigente, new DateOnly(2027, 8, 1)) with
        { Sustituta = new SustitutaTec(EstadoRequerimientoTec.Rechazado) },
        Fila("J incompleto", EstadoRequerimientoTec.Incompleto),
        Fila("K rechazado", EstadoRequerimientoTec.Rechazado, cliente: ClienteDos),
    ];

    private static readonly string[] EnOrdenPorGestionar =
    [
        "H para el pago", "I sustituto rechazado", "J incompleto", "K rechazado",
        "G vencido", "F vencido en tolerancia",
        "E vence en enero", "D vence en marzo",
        "C por subir",
    ];

    private static void VerTodos(IRenderedComponent<Requerimientos> cut) => cut.FindAll("[role=tab]")[1].Click();

    private static Task FiltrarClienteAsync(IRenderedComponent<Requerimientos> cut, string cliente) =>
        cut.InvokeAsync(() => FiltroCliente(cut).ValorChanged.InvokeAsync(cliente));

    private static CampoSelectAvanzado FiltroCliente(IRenderedComponent<Requerimientos> cut) =>
        cut.FindComponents<CampoSelectAvanzado>().Select(c => c.Instance).Single(c => c.EtiquetaAccesible == "Cliente");

    [Fact]
    public void Abre_en_Por_gestionar_con_todos_los_Clientes_y_lo_urgente_antes()
    {
        var cut = Pintar(Todas());

        cut.Find("[role=tab][aria-selected=true]").TextContent.Should().Contain("Por gestionar").And.Contain("9");
        Nombres(cut).Should().Equal(EnOrdenPorGestionar);
        FiltroCliente(cut).Buscable.Should().BeTrue();
        FiltroCliente(cut).Opciones.Select(o => o.Valor).Should().Equal(string.Empty, ClienteDos, ClienteUno);

        VerTodos(cut);

        cut.Find("[role=tab][aria-selected=true]").TextContent.Should().Contain("Todos").And.Contain("11");
        Nombres(cut).Should().Equal([.. EnOrdenPorGestionar, "A vigente", "B a validar"]);
    }

    [Fact]
    public void Lo_que_espera_al_Cliente_no_esta_por_gestionar()
    {
        var porVencer = Fila("Sustituto pendiente", EstadoRequerimientoTec.Validado, VigenciaRequerimientoTec.Proximo, new DateOnly(2027, 1, 1));
        var cut = Pintar(
            porVencer with { Sustituta = new SustitutaTec(EstadoRequerimientoTec.PendienteDeValidar) },
            Fila("A validar", EstadoRequerimientoTec.PendienteDeValidar),
            Fila("Guardado", EstadoRequerimientoTec.Guardado),
            Fila("Vigente", EstadoRequerimientoTec.Validado, VigenciaRequerimientoTec.Vigente, new DateOnly(2027, 1, 1)));

        Nombres(cut).Should().BeEmpty();
        cut.Markup.Should().Contain("No te queda nada por gestionar").And.NotContain("No tienes requerimientos");
        VerTodos(cut);
        Nombres(cut).Should().HaveCount(4);
    }

    [Fact]
    public void Poder_subir_otro_documento_no_lo_pone_por_gestionar_ni_lo_marca_como_urgente()
    {
        var cut = Pintar(Fila("A validar", EstadoRequerimientoTec.PendienteDeValidar, accion: AccionRequerimientoTec.SubirOtro));

        Nombres(cut).Should().BeEmpty();
        cut.Markup.Should().Contain("No te queda nada por gestionar");
        VerTodos(cut);
        cut.FindAll("tbody .req-accion button").Should().ContainSingle()
            .Which.ClassList.Should().NotContain(c => c.Contains("primario"));
    }

    [Fact]
    public void Un_documento_a_la_espera_de_validacion_sigue_por_gestionar_si_vence()
    {
        var cut = Pintar(
            Fila("A validar vigente", EstadoRequerimientoTec.PendienteDeValidar, VigenciaRequerimientoTec.Vigente, new DateOnly(2027, 9, 1)),
            Fila("A validar por vencer", EstadoRequerimientoTec.PendienteDeValidar, VigenciaRequerimientoTec.Proximo, new DateOnly(2027, 1, 1)),
            Fila("A validar vencido", EstadoRequerimientoTec.PendienteDeValidar, VigenciaRequerimientoTec.Vencido, new DateOnly(2026, 11, 1)));

        cut.Find("[role=tab][aria-selected=true]").TextContent.Should().Contain("2");
        Nombres(cut).Should().Equal("A validar vencido", "A validar por vencer");
    }

    [Fact]
    public void Un_sustituto_entregado_saca_de_Por_gestionar_al_Validado_vencido_y_sin_el_se_queda()
    {
        var vencido = Fila("Con sustituto en espera", EstadoRequerimientoTec.Validado, VigenciaRequerimientoTec.Vencido, new DateOnly(2026, 11, 1));
        var cut = Pintar(
            vencido with { Sustituta = new SustitutaTec(EstadoRequerimientoTec.PendienteDeValidar) },
            vencido with { Id = Guid.NewGuid(), Nombre = "Sin sustituto" });

        Nombres(cut).Should().Equal("Sin sustituto");
    }

    [Fact]
    public void Un_documento_Guardado_no_quita_de_Por_gestionar_lo_que_vence()
    {
        // «Guardado» es que el Cliente todavía no puede leerlo: no hay nadie validándolo.
        var cut = Pintar(
            Fila("Sustituto guardado", EstadoRequerimientoTec.Validado, VigenciaRequerimientoTec.Vencido, new DateOnly(2026, 1, 1)) with
            { Sustituta = new SustitutaTec(EstadoRequerimientoTec.Guardado) },
            Fila("Guardado por vencer", EstadoRequerimientoTec.Guardado, VigenciaRequerimientoTec.Proximo, new DateOnly(2027, 1, 1)),
            Fila("Guardado sin fecha", EstadoRequerimientoTec.Guardado));

        Nombres(cut).Should().Equal("Sustituto guardado", "Guardado por vencer");
    }

    [Fact]
    public void Un_Validado_sin_vigencia_confirmada_esta_por_gestionar_y_a_la_espera_no()
    {
        var sinVigencia = Fila("Validado sin vigencia", EstadoRequerimientoTec.Validado);
        var cut = Pintar(
            sinVigencia,
            sinVigencia with
            {
                Id = Guid.NewGuid(),
                Nombre = "Con sustituto en espera",
                Sustituta = new SustitutaTec(EstadoRequerimientoTec.PendienteDeValidar),
            },
            Fila("A la espera sin vigencia", EstadoRequerimientoTec.PendienteDeValidar));

        Nombres(cut).Should().Equal("Validado sin vigencia");
    }

    [Fact]
    public async Task Ningun_filtro_se_quita_solo_al_filtrar_cambiar_de_vista_o_gestionar_una_fila()
    {
        var cut = Pintar(
            Fila("Formación uno", EstadoRequerimientoTec.PendienteDeSubir),
            Fila("Seguro uno", EstadoRequerimientoTec.PendienteDeSubir),
            Fila("Formación dos", EstadoRequerimientoTec.PendienteDeSubir, cliente: ClienteDos),
            Fila("Formación dos validada", EstadoRequerimientoTec.Validado, cliente: ClienteDos),
            Fila("Seguro dos", EstadoRequerimientoTec.PendienteDeSubir, cliente: ClienteDos));
        // El buscador avisa con retardo: se espera a que la lista se filtre.
        await cut.Find("[data-filtro-pantalla]").InputAsync(new ChangeEventArgs { Value = "Formación" });
        cut.Find("[data-estado=PendienteDeSubir]").Click();
        await cut.WaitForAssertionAsync(() => Nombres(cut).Should().Equal("Formación dos", "Formación uno"), TimeSpan.FromSeconds(3));

        await FiltrarClienteAsync(cut, ClienteDos);
        Nombres(cut).Should().Equal("Formación dos");

        VerTodos(cut);
        cut.FindAll("tbody .req-accion button").Single().Click();
        cut.WaitForAssertion(() => cut.Find(".req-recorrido").TextContent.Should().Contain("1 de 1"));
        await cut.InvokeAsync(() => Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("/inbound/requerimientos"));
        await cut.WaitForAssertionAsync(() => Nombres(cut).Should().Equal("Formación dos"));
        FiltroCliente(cut).Valor.Should().Be(ClienteDos);
        // El campo no vuelve a pintar lo tecleado (CampoTexto): la búsqueda puesta se ve en su chip.
        cut.Markup.Should().Contain("Búsqueda: Formación");
        cut.Find("[data-estado=PendienteDeSubir]").GetAttribute("aria-pressed").Should().Be("true");
        cut.Find(".chips-filtros").TextContent.Should().Contain(ClienteDos);
        cut.Find(".limpiar-filtros-barra").Click();
        Nombres(cut).Should().HaveCount(5, "los filtros se quitan a mano");
        FiltroCliente(cut).Valor.Should().BeEmpty();
    }

    [Fact]
    public void Las_columnas_dicen_de_quien_es_de_que_Cliente_y_Centro_y_cuando_vence_sin_textos_de_motivo()
    {
        var cut = Pintar(Fila("Formación", EstadoRequerimientoTec.Rechazado, VigenciaRequerimientoTec.Vigente, new DateOnly(2027, 3, 4)) with
        {
            Motivo = "Falta la firma.",
            Sustituta = new SustitutaTec(EstadoRequerimientoTec.Rechazado, Motivo: "Falta el sello."),
        });

        cut.FindAll("th").Select(t => t.TextContent.Trim()).Should().Equal(
            "Documento", "De quién es", "Cliente y Centro", "Vence", "Estado", "Acción");
        var fila = cut.FindAll("tbody tr").Should().ContainSingle().Which;
        fila.QuerySelector("[data-celda=de-quien]")!.TextContent.Should().Contain("Ana Pérez").And.Contain("Trabajador").And.NotContain("Contratista Uno S.L.");
        fila.QuerySelector("[data-celda=cliente-centro]")!.TextContent.Should().Contain(ClienteUno).And.Contain("Centro Uno");
        fila.QuerySelector("[data-celda=vence]")!.TextContent.Should().Contain("04/03/2027");
        fila.TextContent.Should().NotContain("Motivo").And.NotContain("Falta la firma").And.NotContain("Falta el sello")
            .And.NotContain("no puede entrar");
        fila.QuerySelectorAll(".boton-primario").Should().BeEmpty();
        var boton = fila.QuerySelector(".req-accion button")!;
        boton.TextContent.Trim().Should().Be("Gestionar");
        boton.GetAttribute("aria-label").Should().Be($"Gestionar Formación, Ana Pérez, {ClienteUno}, Centro Uno");
    }

    [Fact]
    public void La_fila_distingue_las_Empresas_cuando_hay_mas_de_una()
    {
        var cut = Pintar(Fila("A", EstadoRequerimientoTec.PendienteDeSubir),
            Fila("B", EstadoRequerimientoTec.PendienteDeSubir) with { Empresa = "Otra Empresa" });
        var sujetos = cut.FindAll("[data-celda=de-quien]");
        sujetos[0].TextContent.Should().Contain("Contratista Uno S.L.");
        sujetos[1].TextContent.Should().Contain("Otra Empresa");
    }

    [Fact]
    public async Task Gestionar_el_siguiente_respeta_la_busqueda_y_omite_las_filas_sin_accion()
    {
        var primero = Fila("A visible", EstadoRequerimientoTec.PendienteDeSubir, accion: AccionRequerimientoTec.Subir);
        var elegido = Fila("C formación", EstadoRequerimientoTec.PendienteDeSubir, accion: AccionRequerimientoTec.Subir);
        var cut = Pintar(primero, Fila("B formación sin acción", EstadoRequerimientoTec.PendienteDeSubir), elegido);
        await cut.Find("[data-filtro-pantalla]").InputAsync(new ChangeEventArgs { Value = "sin acción" });
        cut.WaitForAssertion(() => cut.FindAll("[data-gestion-siguiente]").Should().BeEmpty());
        await cut.Find("[data-filtro-pantalla]").InputAsync(new ChangeEventArgs { Value = "formación" });
        cut.WaitForAssertion(() => Nombres(cut).Should().Equal("B formación sin acción", "C formación"));
        cut.Find("[data-gestion-siguiente]").Click();
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri.Should().EndWith($"/inbound/requerimientos?gestionar={elegido.Id}");
    }

    [Fact]
    public async Task Gestionar_abre_la_pagina_y_el_recorrido_conserva_las_acciones_de_cada_fila()
    {
        var a = Fila("A se sube", EstadoRequerimientoTec.PendienteDeSubir, accion: AccionRequerimientoTec.Subir);
        var b = Fila("B no se sube", EstadoRequerimientoTec.PendienteDeSubir);
        var cut = Pintar(a, b);
        var navegacion = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var botones = cut.FindAll("tbody .req-accion button");
        botones.Should().HaveCount(2);
        await botones[1].ClickAsync(new());
        await cut.WaitForAssertionAsync(() => cut.Find(".req-recorrido").TextContent.Should().Contain("2 de 2"));
        navegacion.Uri.Should().EndWith($"?gestionar={b.Id}");
        cut.Find(".req-barra-gestion").TextContent.Should().Contain("B no se sube").And.Contain("Ana Pérez");
        cut.FindAll("[role=dialog], .sub-zona, [data-subir-gestion]").Should().BeEmpty();
        cut.FindAll(".req-recorrido button")[1].HasAttribute("disabled").Should().BeTrue();
        await cut.FindAll(".req-recorrido button")[0].ClickAsync(new());
        await cut.WaitForAssertionAsync(() => cut.Find(".req-recorrido").TextContent.Should().Contain("1 de 2"));
        navegacion.Uri.Should().EndWith($"?gestionar={a.Id}");
        cut.Find(".sub-zona").Should().NotBeNull();
        cut.FindAll(".req-recorrido button")[0].HasAttribute("disabled").Should().BeTrue();
        await cut.FindAll(".req-recorrido button")[1].ClickAsync(new());
        await cut.WaitForAssertionAsync(() => navegacion.Uri.Should().EndWith($"?gestionar={b.Id}"));
    }

    [Fact]
    public void El_inicio_del_contrato_se_ve_en_lo_que_falta_por_subir_de_un_contrato_que_no_ha_empezado()
    {
        var futuro = new DateOnly(2999, 3, 1);
        var cut = Pintar(
            Fila("A aún no empieza", EstadoRequerimientoTec.PendienteDeSubir) with { InicioContrato = futuro },
            Fila("B ya empezó", EstadoRequerimientoTec.PendienteDeSubir) with { InicioContrato = new DateOnly(2020, 1, 1) },
            Fila("C rechazado", EstadoRequerimientoTec.Rechazado) with { InicioContrato = futuro },
            Fila("D sin fecha", EstadoRequerimientoTec.PendienteDeSubir));

        var lineas = cut.FindAll("[data-inicio-contrato]");

        lineas.Should().ContainSingle().Which.TextContent.Trim().Should().Be("El contrato empieza el 01/03/2999");
        cut.FindAll("tbody tr").Single(f => f.TextContent.Contains("A aún no empieza")).QuerySelector("[data-inicio-contrato]")
            .Should().NotBeNull();
    }

    [Fact]
    public async Task Proximo_y_urgente_se_rotulan_Por_vencer_y_son_una_sola_opcion_del_filtro()
    {
        var cut = Pintar(
            Fila("A próximo", EstadoRequerimientoTec.Validado, VigenciaRequerimientoTec.Proximo, new DateOnly(2027, 3, 1)),
            Fila("B urgente", EstadoRequerimientoTec.Validado, VigenciaRequerimientoTec.Urgente, new DateOnly(2027, 1, 10)),
            Fila("C por subir", EstadoRequerimientoTec.PendienteDeSubir));

        cut.FindAll("[data-por-vencer]").Select(e => e.TextContent.Trim()).Should().Equal("Por vencer", "Por vencer");
        var filtro = cut.FindComponents<PastillaFiltro>()[^1];
        filtro.Instance.Opciones.Where(o => o.Texto == "Por vencer").Should().ContainSingle();

        await cut.InvokeAsync(() => filtro.Instance.ValorChanged.InvokeAsync(nameof(VigenciaRequerimientoTec.Proximo)));

        Nombres(cut).Should().Equal("B urgente", "A próximo");
    }
}
