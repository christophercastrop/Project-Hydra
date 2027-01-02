using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Web.Tests.Email;
using Microsoft.Extensions.Logging;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Web.Features.Inbound.TenantTec.Components;
using CaeManager.Web.Features.Inbound.TenantTec.Pages;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Pantallas del Tenant TEC (Inbound): Requerimientos con su detalle, Subir documento, Quién lee mis documentos y el aviso de
/// contrato nuevo. Los dobles permiten probar también la ausencia de backend.
/// </summary>
public sealed class InboundTenantTecTests : BunitContext
{
    private static readonly Guid PendienteId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid DocumentoRegistroId = Guid.NewGuid();
    private static readonly Guid RechazadoId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid ValidadoId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid OtroClienteEmpresarialId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    public InboundTenantTecTests()
    {
        // Sin ninguna ventana por delante, el aviso de contrato sale en cuanto llega su lectura.
        Services.AddScoped(_ => new CaeManager.Web.Features.Cumplimiento.VentanasObligatorias(null!));
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<AvisoAutorizacionUnica>();
        Services.AddLogging();
        // El aviso de contrato nuevo ya no lo monta Requerimientos sino el Inicio (ComponenteDeInicio); el sustituto sin backend queda registrado por si una prueba lo resuelve.
        Services.AddScoped<IAvisoContratoTenantTec, AvisoContratoTenantTecSinBackend>();
    }

    private static RequerimientoTec Requerimiento(
        Guid id, string cliente, string nombre, EstadoRequerimientoTec estado, AccionRequerimientoTec accion,
        string? motivo = null, bool conDocumento = false, bool aptitud = false,
        IReadOnlyList<NivelRequerimientoTec>? niveles = null, IReadOnlyList<VersionDocumentoTec>? historial = null) =>
        new(id, cliente, nombre, "Montajes Moncayo S.L.", "Contratista", EntidadRequerimientoTec.Trabajador, "Luis Gómez Ara", "DNI 12345678Z",
            "Planta Zaragoza Norte", estado, VigenciaRequerimientoTec.Vigente, new DateOnly(2027, 3, 4), conDocumento ? 2 : 0, motivo, null,
            "Certificado con resultado «Apto».", accion, accion == AccionRequerimientoTec.Subir, conDocumento, aptitud,
            [new CriterioLecturaTec("Fecha de emisión", LecturaCampoTec.Correcto), new CriterioLecturaTec("Firma y sello", LecturaCampoTec.Error)],
            niveles ?? [new NivelRequerimientoTec("Legal")],
            historial ?? [], Entrega: EstadoEntregaTec.LecturaVigente);

    private static IReadOnlyList<RequerimientoTec> Datos() =>
    [
        Requerimiento(PendienteId, "Logística Delta Sur S.A.", "Aptitud médica", EstadoRequerimientoTec.PendienteDeSubir, AccionRequerimientoTec.Subir,
            aptitud: true, niveles:
            [
                new NivelRequerimientoTec("Legal"),
                new NivelRequerimientoTec("Riesgo"),
            ]),
        Requerimiento(RechazadoId, "Logística Delta Sur S.A.", "Formación en altura", EstadoRequerimientoTec.Rechazado, AccionRequerimientoTec.Subir,
            motivo: "Documento ilegible", conDocumento: true,
            historial: [new VersionDocumentoTec(Guid.NewGuid(), new DateTimeOffset(2026, 11, 5, 17, 20, 0, TimeSpan.Zero),
                EstadoRequerimientoTec.Rechazado, "Javier Lacasa", false, "Documento ilegible", new DateOnly(2026, 11, 4))]),
        Requerimiento(ValidadoId, "Logística Delta Sur S.A.", "Alta en la Seguridad Social", EstadoRequerimientoTec.Validado, AccionRequerimientoTec.Ninguna),
        Requerimiento(OtroClienteEmpresarialId, "Frío Industrial Cierzo S.L.", "Seguro de responsabilidad civil", EstadoRequerimientoTec.PendienteDeValidar, AccionRequerimientoTec.Ninguna),
    ];

    private sealed record TenantFijo(Guid? TenantId) : ITenantActual;

    private sealed class RequerimientosDoble(bool disponible, IReadOnlyList<RequerimientoTec> datos) : IRequerimientosTenantTec
    {
        public int ConsultasDeDisponibilidad { get; private set; }

        public bool Disponible
        {
            get
            {
                ConsultasDeDisponibilidad++;
                return disponible;
            }
        }

        public IReadOnlyList<RequerimientoTec> Datos { get; set; } = datos;

        public Task<IReadOnlyList<RequerimientoTec>>? Lectura { get; set; }

        public List<bool> RefrescosSolicitados { get; } = [];
        public int Lecturas => RefrescosSolicitados.Count;

        public Task<IReadOnlyList<RequerimientoTec>> ListarAsync(bool refresco = false, CancellationToken ct = default)
        {
            RefrescosSolicitados.Add(refresco);
            return Lectura ?? Task.FromResult(Datos);
        }
    }

    private sealed class SubidaDoble(bool disponible, RespuestaSubidaTec respuesta) : ISubidaDocumentoTenantTec
    {
        public bool Disponible => disponible;

        public SolicitudSubidaTec? Recibida { get; private set; }
        public int Envios { get; private set; }
        public Task<RespuestaSubidaTec>? EnCurso { get; init; }

        public Task<RespuestaSubidaTec> SubirAsync(SolicitudSubidaTec solicitud, CancellationToken ct = default)
        {
            Envios++;
            Recibida = solicitud;
            return EnCurso ?? Task.FromResult(respuesta);
        }
    }

    private void UsarSinBackend()
    {
        Services.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecSinBackend>();
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();
        Services.AddScoped<IQuienLeeTenantTec, QuienLeeTenantTecSinBackend>();
        Services.AddScoped<IAvisoContratoTenantTec, AvisoContratoTenantTecSinBackend>();
    }

    private static IElement Boton(IRenderedComponent<IComponent> cut, string texto) =>
        cut.FindAll("button").First(b => b.TextContent.Trim() == texto);

    // El drawer se pinta sobre la lista: el «Subir» de la fila y el del drawer no son el mismo botón.
    private static IElement BotonDelDialogo(IRenderedComponent<IComponent> cut, string texto) =>
        cut.Find("[role=dialog]").QuerySelectorAll("button").First(b => b.TextContent.Trim() == texto);

    // ---- Tarjeta 7 · Requerimientos ------------------------------------------------------------------------------------

    [Fact]
    public async Task Requerimientos_si_se_agota_el_tiempo_de_lectura_avisa_sin_simular_un_vacio_y_al_volver_carga_los_datos()
    {
        var lectura = new TaskCompletionSource<IReadOnlyList<RequerimientoTec>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registro = new RegistroQueCapturaTodo<Requerimientos>();
        Services.AddSingleton<ILogger<Requerimientos>>(registro);
        var doble = new RequerimientosDoble(true, Datos()) { Lectura = lectura.Task };
        Services.AddScoped<IRequerimientosTenantTec>(_ => doble);
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();
        var cut = Render<Requerimientos>();
        cut.Find(".esqueleto-lista[aria-busy=true]");

        lectura.SetException(new TaskCanceledException("Tiempo agotado", new TimeoutException()));

        await cut.WaitForStateAsync(() => cut.FindAll(".esqueleto-lista").Count == 0, TimeSpan.FromSeconds(5));
        cut.Markup.Should().NotContain("No tienes requerimientos").And.Contain("No se han podido cargar los datos");
        cut.FindAll("table").Should().BeEmpty();
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Error, "el aviso sale de la propia página y no del límite de errores").Which.Excepcion.Should().BeOfType<TaskCanceledException>();

        await DisposeComponentsAsync();
        doble.Lectura = null;
        var vuelta = Render<Requerimientos>();
        vuelta.FindAll("tbody tr").Should().NotBeEmpty();
        vuelta.Markup.Should().NotContain("No se han podido cargar los datos");
    }

    [Fact]
    public async Task Requerimientos_si_se_cierra_la_pagina_con_la_lectura_en_vuelo_no_registra_error_ni_avisa()
    {
        var registro = new RegistroQueCapturaTodo<Requerimientos>();
        Services.AddSingleton<ILogger<Requerimientos>>(registro);
        var lectura = new TaskCompletionSource<IReadOnlyList<RequerimientoTec>>();
        var doble = new RequerimientosDoble(true, Datos()) { Lectura = lectura.Task };
        Services.AddScoped<IRequerimientosTenantTec>(_ => doble);
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();
        var cut = Render<Requerimientos>();
        cut.Find(".esqueleto-lista[aria-busy=true]");

        await DisposeComponentsAsync();
        lectura.SetCanceled();
        await Task.Delay(300);

        registro.Entradas.Should().BeEmpty("cerrar la página cancela la lectura y eso no es un fallo");
    }

    [Fact]
    public void Requerimientos_sin_backend_avisa_de_que_todavia_no_esta_disponible_y_no_enseña_ninguna_lista()
    {
        UsarSinBackend();

        var cut = Render<Requerimientos>();

        cut.Markup.Should().Contain("Los requerimientos todavía no están disponibles");
        cut.FindAll("table").Should().BeEmpty();
        cut.Find("h1").TextContent.Should().Contain("Requerimientos");
    }

    [Fact]
    public async Task Requerimientos_ofrece_el_enlace_a_firmar_la_informacion_del_Centro_y_lleva_a_su_pantalla()
    {
        UsarSinBackend();

        var cut = Render<Requerimientos>();
        var enlace = cut.Find("[data-accion=firmar-informacion-centro]");

        enlace.TextContent.Trim().Should().Be("Firmar información del Centro");
        await enlace.ClickAsync(new MouseEventArgs());
        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith("/inbound/informacion-centro-tec");
    }

    [Fact]
    public void Requerimientos_no_ofrece_la_entrada_a_la_informacion_del_Centro_con_encargo_de_administracion_no_pleno()
    {
        UsarSinBackend();
        var porEncargo = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(CaeManager.Web.Services.RolEfectivoDelWorkspaceMiddleware.TipoClaimEncargoAdministracion, "1")],
            "prueba"));

        var cut = Render<Requerimientos>(p => p.AddCascadingValue(
            Task.FromResult(new Microsoft.AspNetCore.Components.Authorization.AuthenticationState(porEncargo))));

        cut.FindAll("[data-accion=firmar-informacion-centro]").Should().BeEmpty("el área entera queda fuera del encargo no pleno");
        cut.Find("h1").TextContent.Should().Contain("Requerimientos");
    }

    [Fact]
    public void Requerimientos_ofrece_la_entrada_a_la_informacion_del_Centro_con_encargo_pleno()
    {
        UsarSinBackend();
        var pleno = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [
                new System.Security.Claims.Claim(CaeManager.Web.Services.RolEfectivoDelWorkspaceMiddleware.TipoClaimEncargoAdministracion, "1"),
                new System.Security.Claims.Claim(CaeManager.Web.Services.RolEfectivoDelWorkspaceMiddleware.TipoClaimEncargoPleno, "1"),
            ],
            "prueba"));

        var cut = Render<Requerimientos>(p => p.AddCascadingValue(
            Task.FromResult(new Microsoft.AspNetCore.Components.Authorization.AuthenticationState(pleno))));

        cut.FindAll("[data-accion=firmar-informacion-centro]").Should().ContainSingle();
    }

    private static Task VerTodosAsync(IRenderedComponent<Requerimientos> cut) =>
        cut.FindAll("[role=tab]")[1].ClickAsync(new MouseEventArgs());

    private static async Task SeleccionarLogisticaAsync(IRenderedComponent<Requerimientos> cut)
    {
        await VerTodosAsync(cut);
        var filtro = cut.FindComponents<CampoSelectAvanzado>().Select(c => c.Instance).Single(c => c.EtiquetaAccesible == "Cliente");
        await cut.InvokeAsync(() => filtro.ValorChanged.InvokeAsync("Logística Delta Sur S.A."));
    }

    [Fact]
    public async Task Requerimientos_pinta_la_lista_unica_con_filtro_de_Cliente_franja_de_estados_y_Gestionar_en_cada_fila()
    {
        Services.AddScoped<IRequerimientosTenantTec>(_ => new RequerimientosDoble(true, Datos()));
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();

        var cut = Render<Requerimientos>();

        cut.Find("h1").TextContent.Should().Contain("Requerimientos");
        cut.FindAll(".cabecera-pagina-kicker").Should().BeEmpty("el grupo del menú ya está en las migas: Outbound tampoco pone antetítulo");
        var pestañas = cut.FindAll("[role=tab]").Select(t => t.TextContent).ToList();
        pestañas.Should().HaveCount(2);
        pestañas[0].Should().Contain("Por gestionar").And.Contain("2");
        pestañas[1].Should().Contain("Todos").And.Contain("4");
        cut.FindAll("tbody tr").Should().HaveCount(2);
        await SeleccionarLogisticaAsync(cut);
        var franja = cut.Find(".franja-estado").TextContent;
        foreach (var estado in new[] { "Rechazado", "Pendiente de subir", "Incompleto", "Pendiente de validar", "Validado" })
        {
            franja.Should().Contain(estado);
        }

        cut.FindAll("th").Select(t => t.TextContent.Trim()).Should().Equal(
            "Documento", "De quién es", "Cliente y Centro", "Vence", "Estado", "Acción");
        var filas = cut.FindAll("tbody tr");
        filas.Should().HaveCount(3);
        filas.Single(f => f.TextContent.Contains("Aptitud médica")).TextContent.Should().Contain("Cubre 2 niveles: Legal, Riesgo");
        filas.Single(f => f.TextContent.Contains("Formación en altura")).TextContent.Should().NotContain("Documento ilegible",
            "el motivo se lee en la ficha y en el panel de subida");
        filas.Should().OnlyContain(f => f.QuerySelectorAll(".req-accion button").Single().TextContent.Trim() == "Gestionar");
    }

    [Fact]
    public void Guardado_se_filtra_y_el_detalle_explica_que_el_documento_no_se_entrega()
    {
        var guardado = Datos()[0] with
        {
            Estado = EstadoRequerimientoTec.Guardado,
            Entrega = EstadoEntregaTec.SinEntrega,
            HayDocumento = true,
            Accion = AccionRequerimientoTec.Ninguna,
        };
        Services.AddScoped<IRequerimientosTenantTec>(_ => new RequerimientosDoble(true, [guardado, Datos()[1]]));
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();
        var cut = Render<Requerimientos>();
        cut.FindAll("[role=tab]")[1].Click();

        cut.Find("[data-estado=Guardado]").Click();
        cut.FindAll("tbody tr").Should().ContainSingle().Which.TextContent.Should().Contain("Guardado");
        cut.Find(".req-nombre").Click();
        cut.Find("[role=dialog]").TextContent.Should().Contain("Ahora mismo no se entregan ni se validan.")
            .And.NotContain("Pendiente de validar");
    }

    [Fact]
    public async Task Al_recargar_sin_documentos_guardados_el_filtro_Guardado_sigue_puesto()
    {
        var datos = Datos();
        var guardado = datos[2] with { Estado = EstadoRequerimientoTec.Guardado, Entrega = EstadoEntregaTec.SinEntrega, HayDocumento = true };
        var lista = new RequerimientosDoble(true, [guardado, datos[0], datos[1]]);
        Services.AddScoped<IRequerimientosTenantTec>(_ => lista);
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido)));
        var cut = Render<Requerimientos>();
        await VerTodosAsync(cut);
        cut.Find("[data-estado=Guardado]").Click();
        cut.Find("[data-estado=PendienteDeSubir]").Click();
        cut.FindAll("tbody tr").Should().HaveCount(2);

        cut.Render(p => p.Add(x => x.RequerimientoId, PendienteId));
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "aptitud.pdf"));
        EscribirEmision(cut);
        await BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());
        lista.Datos =
        [
            datos[2],
            datos[0] with { Estado = EstadoRequerimientoTec.PendienteDeValidar, HayDocumento = true, Accion = AccionRequerimientoTec.Ninguna },
            datos[1],
        ];
        await BotonDelDialogo(cut, "Continuar").ClickAsync(new MouseEventArgs());
        cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));

        cut.Find("[data-estado=Guardado]").GetAttribute("aria-pressed").Should().Be("true");
        cut.Find("[data-estado=PendienteDeSubir]").GetAttribute("aria-pressed").Should().Be("true");
        cut.Find("[data-estado=Guardado]").Click();
        cut.Find("[data-estado=PendienteDeSubir]").Click();
        cut.FindAll("tbody tr").Should().HaveCount(3);
    }

    [Fact]
    public async Task Requerimientos_el_filtro_de_estado_acota_la_lista_y_sin_coincidencias_dice_que_ninguna_coincide()
    {
        Services.AddScoped<IRequerimientosTenantTec>(_ => new RequerimientosDoble(true, Datos()));
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();
        var cut = Render<Requerimientos>();

        await SeleccionarLogisticaAsync(cut);
        await cut.Find("[data-estado=Rechazado]").ClickAsync(new MouseEventArgs());

        cut.FindAll("tbody tr").Should().ContainSingle().Which.TextContent.Should().Contain("Formación en altura");

        await cut.Find("[data-estado=Rechazado]").ClickAsync(new MouseEventArgs());
        cut.FindAll("tbody tr").Should().HaveCount(3);
        await cut.Find("input[type=search]").InputAsync(new ChangeEventArgs { Value = "zzz" });

        // El buscador espera 300 ms antes de filtrar.
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Ningún requerimiento coincide con los filtros."), TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Requerimientos_el_nombre_abre_el_detalle_con_criterio_motivos_niveles_e_historial_y_sin_documento_dice_que_falta()
    {
        Services.AddScoped<IRequerimientosTenantTec>(_ => new RequerimientosDoble(true, Datos()));
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();
        var cut = Render<Requerimientos>();

        await SeleccionarLogisticaAsync(cut);
        await cut.FindAll("button.req-nombre").First(b => b.TextContent == "Aptitud médica").ClickAsync(new MouseEventArgs());

        var detalle = cut.Find("[role=dialog]").TextContent;
        detalle.Should().Contain("Todavía no has subido ningún documento.");
        detalle.Should().Contain("Criterio de aceptación");
        detalle.Should().Contain("Por qué se pide");
        detalle.Should().Contain("Se pide una sola vez: un documento cubre los 2 niveles.");
        detalle.Should().Contain("Sin documentos anteriores.");
        cut.Find("[role=dialog]").QuerySelectorAll("li").Should().Contain(li => li.TextContent.Contains("Firma y sello") && li.TextContent.Contains("No coincide"));
    }

    [Fact]
    public async Task Requerimientos_con_documento_el_detalle_ensena_el_motivo_del_rechazo_y_el_historial()
    {
        Services.AddScoped<IRequerimientosTenantTec>(_ => new RequerimientosDoble(true, Datos()));
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();
        var cut = Render<Requerimientos>();

        await SeleccionarLogisticaAsync(cut);
        await cut.FindAll("button.req-nombre").First(b => b.TextContent == "Formación en altura").ClickAsync(new MouseEventArgs());

        var detalle = cut.Find("[role=dialog]").TextContent;
        detalle.Should().Contain("Motivo del rechazo: Documento ilegible");
        detalle.Should().Contain("Último documento");
        detalle.Should().Contain("Subido por Javier Lacasa");
        detalle.Should().Contain("Emisión 04/11/2026");
    }

    // ---- Tarjeta 12 · Subir documento ----------------------------------------------------------------------------------

    [Fact]
    public void SubirDocumento_en_la_ruta_de_subida_muestra_el_requerimiento_y_deja_Subir_deshabilitado_con_su_motivo_sin_backend()
    {
        Services.AddScoped<IRequerimientosTenantTec>(_ => new RequerimientosDoble(true, Datos()));
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();

        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, PendienteId));

        var dialogo = cut.Find("[role=dialog]");
        dialogo.TextContent.Should().Contain("Subir documento");
        dialogo.TextContent.Should().Contain("Aptitud médica");
        dialogo.TextContent.Should().Contain("Cliente");
        dialogo.QuerySelector(".aviso-certificado-aptitud")!.TextContent.Trim().Should().Be(
            "Sube solo el certificado de aptitud, nunca el informe médico ni los resultados de las pruebas. Son datos de salud y el sistema " +
            "no comprueba si el archivo los contiene: se guarda todo lo que subas, y las empresas autorizadas podrán consultarlo, " +
            "descargarlo y quedarse una copia al validarlo.");
        dialogo.TextContent.Should().Contain("PDF, Word (.docx) o foto (JPG, PNG). Hasta 10 MB por archivo, 20 archivos y 50 MB en total.");
        dialogo.TextContent.Should().Contain("Usar la cámara");
        dialogo.TextContent.Should().Contain("Comprobación al momento");
        var subir = BotonDelDialogo(cut, "Subir documento");
        subir.HasAttribute("disabled").Should().BeTrue();
        subir.GetAttribute("title").Should().Contain("todavía no está disponible");
    }

    [Fact]
    public void SubirDocumento_permite_quitar_el_invalido_anadir_otra_seleccion_y_cambiar_el_orden()
    {
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido));
        Services.AddScoped<IRequerimientosTenantTec>(_ => new RequerimientosDoble(true, Datos()));
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => subida);
        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, PendienteId));

        cut.Find(".sub-archivos").HasAttribute("hidden").Should().BeTrue();
        cut.Find(".sub-zona input").HasAttribute("multiple").Should().BeTrue();
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "uno.pdf"),
            InputFileContent.CreateFromText("zip", "datos.zip"));
        EscribirEmision(cut);
        BotonDelDialogo(cut, "Subir documento").HasAttribute("disabled").Should().BeTrue();
        cut.Find("[role=dialog]").TextContent.Should().Contain("2 (datos.zip)");
        cut.FindAll(".sub-archivos li")[1].QuerySelectorAll("button").Single(b => b.TextContent.Trim() == "Quitar").Click();
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "dos.pdf"));
        BotonDelDialogo(cut, "Mover después").Click();
        cut.FindAll(".sub-archivos li > span")
            .Select(e => e.TextContent).Should().Equal("dos.pdf", "uno.pdf");
        ConfirmarMismoDocumento(cut);

        BotonDelDialogo(cut, "Subir documento").Click();

        subida.Envios.Should().Be(1);
        subida.Recibida!.Archivos.Select(a => a.NombreArchivo).Should().Equal("dos.pdf", "uno.pdf");
    }

    [Fact]
    public void SubirDocumento_conserva_el_selector_anterior_hasta_quitar_su_ultimo_archivo()
    {
        Services.AddScoped<IRequerimientosTenantTec>(_ => new RequerimientosDoble(true, Datos()));
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido)));
        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, PendienteId));
        var anterior = cut.FindComponent<InputFile>();
        var entrada = anterior.Instance;
        anterior.UploadFiles(InputFileContent.CreateFromText("%PDF", "uno.pdf"),
            InputFileContent.CreateFromText("%PDF", "dos.pdf"));
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "tres.pdf"));

        cut.FindComponents<InputFile>()[^2].Instance.Should().BeSameAs(entrada);
        cut.Find("button[aria-label='Quitar uno.pdf']").Click();
        cut.FindComponents<InputFile>()[^2].Instance.Should().BeSameAs(entrada);
        cut.Find("button[aria-label='Quitar dos.pdf']").Click();

        cut.FindAll(".sub-zona input").Should().HaveCount(2);
        cut.FindComponents<InputFile>().Select(c => c.Instance).Should().NotContain(entrada);
        cut.Find(".sub-archivos li > span").TextContent.Should().Be("tres.pdf");
    }

    [Fact]
    public void SubirDocumento_identifica_las_acciones_anuncia_los_cambios_y_recoloca_el_foco()
    {
        Services.AddScoped<IRequerimientosTenantTec>(_ => new RequerimientosDoble(true, Datos()));
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido)));
        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, PendienteId));
        string Anuncio() => cut.Find(".sub-anuncio[aria-live=polite]").TextContent;
        // bUnit pierde el identificador del elemento al repintarlo: se comparan las referencias que guarda el componente.
        void ComprobarFoco(int veces, ElementReference esperado) =>
            ((ElementReference)JSInterop.VerifyFocusAsyncInvoke(veces)[^1].Arguments[0]!).Id.Should().Be(esperado.Id);
        ElementReference Selector() => cut.FindComponents<InputFile>()[0].Instance.Element!.Value;
        ElementReference Fila(int posicion)
        {
            const BindingFlags interno = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var archivos = (System.Collections.IList)typeof(SubirDocumento).GetField("_archivos", interno)!
                .GetValue(cut.FindComponent<SubirDocumento>().Instance)!;
            var adjunto = archivos[posicion]!;
            return (ElementReference)adjunto.GetType().GetProperty("Fila", interno)!.GetValue(adjunto)!;
        }

        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "uno.pdf"),
            InputFileContent.CreateFromText("%PDF", "dos.pdf"));

        Anuncio().Should().Contain("Archivos añadidos: 2");
        ComprobarFoco(1, Selector());
        cut.Find(".sub-archivos li").QuerySelectorAll("button").Select(b => b.GetAttribute("aria-label"))
            .Should().Equal("Mover antes uno.pdf", "Mover después uno.pdf", "Quitar uno.pdf");
        cut.Find("button[aria-label='Mover después uno.pdf']").Click();
        Anuncio().Should().Contain("uno.pdf ocupa la posición 2 de 2");
        ComprobarFoco(2, Fila(0));
        cut.Find("button[aria-label='Mover antes uno.pdf']").Click();
        Anuncio().Should().Contain("uno.pdf ocupa la posición 1 de 2");
        ComprobarFoco(3, Fila(1));
        cut.Find("button[aria-label='Quitar uno.pdf']").Click();
        Anuncio().Should().Contain("Se ha quitado uno.pdf");
        ComprobarFoco(4, Fila(0));
        cut.Find("button[aria-label='Quitar dos.pdf']").Click();
        ComprobarFoco(5, Selector());
    }

    [Fact]
    public void SubirDocumento_rechaza_la_seleccion_excesiva_sin_recortarla()
    {
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido));
        Services.AddScoped<IRequerimientosTenantTec>(_ => new RequerimientosDoble(true, Datos()));
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => subida);
        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, PendienteId));

        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "primero.pdf"));
        EscribirEmision(cut);
        cut.FindComponent<InputFile>().UploadFiles(Enumerable.Range(1, 20)
            .Select(i => InputFileContent.CreateFromText("%PDF", $"{i}.pdf")).ToArray());

        cut.Find("[role=dialog] [role=alert]").TextContent.Should().Contain("No se ha añadido ningún archivo").And.Contain("20 archivos");
        cut.FindAll(".sub-archivos li").Should().ContainSingle().Which.TextContent.Should().Contain("primero.pdf");
        BotonDelDialogo(cut, "Subir documento").HasAttribute("disabled").Should().BeFalse();
        BotonDelDialogo(cut, "Subir documento").Click();
        subida.Envios.Should().Be(1);
        subida.Recibida!.Archivos.Should().ContainSingle().Which.NombreArchivo.Should().Be("primero.pdf");
    }

    [Fact]
    public async Task Un_rechazo_por_la_fecha_de_emision_se_pinta_junto_a_ella_y_se_va_al_cambiarla()
    {
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Error, Mensaje: "Ya estaría vencido.", EnFechaEmision: true));
        var cut = PrepararSubida(subida, new RequerimientosDoble(true, Datos()));

        await BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());

        cut.Find(".sub-campos .campo-mensaje-error").TextContent.Should().Be("Ya estaría vencido.");
        cut.FindAll(".sub-campos input")[0].GetAttribute("aria-invalid").Should().Be("true");
        BotonDelDialogo(cut, "Subir documento").HasAttribute("disabled").Should().BeTrue("con la misma fecha volvería a rechazarse");

        EscribirEmision(cut, "2024-02-02");

        cut.FindAll(".sub-campos .campo-mensaje-error").Should().BeEmpty();
        BotonDelDialogo(cut, "Subir documento").HasAttribute("disabled").Should().BeFalse();
    }

    [Theory]
    [InlineData("es-ES", "Si este tipo de documento calcula el vencimiento a partir de la emisión, se aplica la fecha que llegue antes: la calculada o la que escribas aquí.")]
    [InlineData("ca-ES", "Si aquest tipus de document calcula el venciment a partir de l’emissió, s’aplica la data que arribi abans: la calculada o la que escriguis aquí.")]
    public void La_ayuda_del_vencimiento_dice_que_vale_la_fecha_que_llegue_antes(string cultura, string ayuda)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultura);
        try
        {
            var cut = PrepararSubida(new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido)),
                new RequerimientosDoble(true, Datos()));

            cut.Find("[data-ayuda-vencimiento]").TextContent.Trim().Should().Be(ayuda);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    private static void EscribirEmision(IRenderedComponent<IComponent> cut, string fecha = "2024-01-02") =>
        cut.FindAll(".sub-campos input")[0].Input(fecha);

    // Con varios archivos hay que confirmar que son páginas de un mismo documento.
    private static void ConfirmarMismoDocumento(IRenderedComponent<IComponent> cut) => cut.Find("#sub-mismo-documento").Change(true);

    private IRenderedComponent<Requerimientos> Gestion(Guid id, RequerimientosDoble lista, SubidaDoble subida)
    {
        Services.AddScoped<IRequerimientosTenantTec>(_ => lista);
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => subida);
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/inbound/requerimientos?gestionar={id}");
        return Render<Requerimientos>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Gestion_destaca_el_vencimiento_y_solo_la_emision_conocida(bool conOriginal)
    {
        var fila = Datos()[2] with
        {
            HayDocumento = true,
            Vigencias = 1,
            Vigencia = VigenciaRequerimientoTec.Proximo,
            Original = conOriginal ? new OriginalParaCorreccionTec(Guid.NewGuid(), Guid.NewGuid())
            {
                Fechas = new FechasDelOriginalTec(DateTime.UtcNow, new DateOnly(2026, 3, 4))
            } : null
        };
        var cut = Gestion(fila.Id, new RequerimientosDoble(true, [fila]),
            new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido)));

        cut.Find(".det-estado .req-pastillas [data-por-vencer]").TextContent.Should().Be("Por vencer");
        var fechas = cut.FindAll(".det-fechas dd").Select(e => e.TextContent).ToArray();
        fechas.Should().Equal(conOriginal ? new[] { "04/03/2026", "04/03/2027" } : new[] { "04/03/2027" });
        cut.Find(".det-estado").TextContent.Should().NotContain("hasta 04/03/2027");
    }

    [Fact]
    public void Gestion_conserva_el_aviso_de_vigencia_sin_confirmar_aunque_haya_fecha_de_emision()
    {
        var fila = Datos()[2] with
        {
            HayDocumento = true,
            Vigencias = 1,
            Vigencia = VigenciaRequerimientoTec.SinVigencia,
            Hasta = null,
            Original = new OriginalParaCorreccionTec(Guid.NewGuid(), Guid.NewGuid())
            {
                Fechas = new FechasDelOriginalTec(DateTime.UtcNow, new DateOnly(2026, 3, 4))
            }
        };
        var cut = Gestion(fila.Id, new RequerimientosDoble(true, [fila]),
            new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido)));

        cut.Find(".det-fechas dd").TextContent.Should().Be("04/03/2026");
        cut.Find(".det-estado").TextContent.Should().Contain("Validado").And.Contain("Sin vigencia");
    }

    [Fact]
    public void Gestion_explicita_una_sola_vez_la_entrega_del_documento_propio_del_Centro()
    {
        var fila = Datos()[0] with
        {
            Accion = AccionRequerimientoTec.Ninguna,
            AdmiteSubida = false,
            Impedimento = ImpedimentoSubidaTec.DocumentoDelCentro
        };
        var cut = Gestion(fila.Id, new RequerimientosDoble(true, [fila]),
            new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido)));

        cut.FindAll("[data-impedimento-subida]").Should().ContainSingle();
        cut.Find(".sub-archivo [data-impedimento-subida]").TextContent.Should()
            .Be("Este requerimiento está bloqueado. Consulta con el Cliente cómo entregar el documento específico para este Centro.");
        cut.Markup.Should().NotContain("No hay que subir ningún documento.");
        cut.FindAll("[data-subir-gestion], input[type=file]").Should().BeEmpty();
    }

    [Fact]
    public void Gestion_reune_motivo_criterio_y_archivo_sin_otra_lectura()
    {
        var lista = new RequerimientosDoble(true, Datos());
        var cut = Gestion(RechazadoId, lista, new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido)));
        cut.Find("h1").TextContent.Should().Contain("Gestionar requerimiento");
        cut.Find(".det-estado").TextContent.Should().Contain("Documento ilegible").And.Contain("Rechazado");
        cut.Find(".det-criterio").TextContent.Should().Contain("Certificado con resultado");
        cut.Find(".sub-archivo .sub-zona").Should().NotBeNull();
        cut.FindAll(".det-datos-gestion .sub-accion").Should().BeEmpty();
        cut.Find(".sub-gestion > .sub-accion [data-subir-gestion]");
        cut.FindAll(".det-datos-gestion .det-estado + .sub-fechas .sub-campos input").Should().HaveCount(2);
        cut.FindAll("[role=dialog], .req-tabla, .det-historial, iframe").Should().BeEmpty();
        lista.Lecturas.Should().Be(1);
    }

    [Fact]
    public async Task La_vista_rapida_en_catalan_abre_el_original_de_la_fila_y_lo_retira_al_cerrar()
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("ca-ES");
            var original = new OriginalParaCorreccionTec(Guid.NewGuid(), Guid.NewGuid());
            var fila = Datos()[1] with { Original = original };
            var cut = Render<DetalleRequerimiento>(p => p.Add(x => x.Requerimiento, fila).Add(x => x.Visible, true));

            var boton = cut.Find(".det-visor [data-ver-original]");
            boton.TextContent.Trim().Should().Be("Veure el document original");
            cut.FindAll("iframe, .det-visor a").Should().BeEmpty();
            await boton.ClickAsync(new MouseEventArgs());
            var ruta = $"/documentos/{original.DocumentoId}/archivo";
            cut.Find(".det-visor iframe").GetAttribute("src").Should().Be(ruta);
            cut.Find(".det-visor a").GetAttribute("href").Should().Be(ruta);
            await cut.Find(".det-visor [data-ver-original]").ClickAsync(new MouseEventArgs());
            cut.FindAll("iframe, .det-visor a").Should().BeEmpty();

            var sinId = fila with { Original = original with { DocumentoId = Guid.Empty } };
            cut.Render(p => p.Add(x => x.Requerimiento, sinId).Add(x => x.Visible, true));
            cut.FindAll("iframe, .det-visor a, [data-ver-original]").Should().BeEmpty();
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task El_original_de_salud_solo_se_abre_a_peticion_y_el_cambio_de_version_cierra_el_visor()
    {
        var original = new OriginalParaCorreccionTec(Guid.NewGuid(), Guid.NewGuid())
        {
            Fechas = new FechasDelOriginalTec(new DateTime(2026, 12, 21, 23, 30, 0, DateTimeKind.Utc), new DateOnly(2026, 12, 20)),
        };
        var fila = Datos()[0] with
        {
            ContratoAccesoId = Guid.NewGuid(),
            HayDocumento = true,
            Original = original,
            Estado = EstadoRequerimientoTec.PendienteDeValidar,
            Accion = AccionRequerimientoTec.SubirOtro,
        };
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();
        var cut = Render<SubirDocumento>(p => p.Add(x => x.Requerimiento, fila)
            .Add(x => x.EnPagina, true).Add(x => x.Visible, true));
        cut.FindAll("iframe, [data-ver-historial]").Should().BeEmpty();
        cut.Find(".original-requerimiento").TextContent.Should().Contain("22/12/2026 · 00:30");
        cut.Markup.Should().NotContain(original.DocumentoId.ToString());
        await cut.Find("[data-ver-original]").ClickAsync(new MouseEventArgs());
        cut.Find(".sub-archivo iframe").GetAttribute("src").Should().Be($"/documentos/{original.DocumentoId}/archivo");
        cut.Find(".aviso-certificado-aptitud").Should().NotBeNull();

        void Cambiar(OriginalParaCorreccionTec? otro) => cut.Render(p => p
            .Add(x => x.Requerimiento, fila with { Original = otro }).Add(x => x.EnPagina, true).Add(x => x.Visible, true));
        Cambiar(original with { Version = Guid.NewGuid() });
        cut.FindAll("iframe").Should().BeEmpty();
        cut.FindAll("[data-ver-original]").Should().BeEmpty("la subida todavía coteja la versión anterior");
        Cambiar(original with { DocumentoId = Guid.NewGuid() });
        cut.FindAll("iframe, [data-ver-original]").Should().BeEmpty();

        Cambiar(original);
        await cut.Find("[data-ver-original]").ClickAsync(new MouseEventArgs());
        cut.Find(".sub-archivo iframe").GetAttribute("src").Should().Be($"/documentos/{original.DocumentoId}/archivo");
        Cambiar(original with { Fechas = new FechasDelOriginalTec(default, default) { SinArchivo = true } });
        cut.FindAll("iframe, [data-ver-original]").Should().BeEmpty();
        Cambiar(original);
        cut.FindAll("iframe, .original-requerimiento a").Should().BeEmpty();
        cut.Find("[data-ver-original]").GetAttribute("aria-expanded").Should().Be("false");
        Cambiar(null);
        cut.FindAll("iframe, [data-ver-original]").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Gestion_permite_consultar_el_original_vencido_solo_al_pedirlo(bool permiteSubir)
    {
        var original = new OriginalParaCorreccionTec(Guid.NewGuid(), Guid.NewGuid())
        {
            Fechas = new FechasDelOriginalTec(new DateTime(2026, 9, 1, 10, 0, 0, DateTimeKind.Utc), new DateOnly(2026, 8, 31)),
        };
        var fila = Datos()[1] with
        {
            HayDocumento = false,
            Vigencias = 0,
            Vigencia = VigenciaRequerimientoTec.Vencido,
            Estado = EstadoRequerimientoTec.PendienteDeSubir,
            Accion = permiteSubir ? AccionRequerimientoTec.Subir : AccionRequerimientoTec.Ninguna,
            AdmiteSubida = permiteSubir,
            Original = original,
        };
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();
        var cut = Render<SubirDocumento>(p => p.Add(x => x.Requerimiento, fila)
            .Add(x => x.EnPagina, true).Add(x => x.Visible, permiteSubir));

        cut.FindAll("iframe, .original-requerimiento a").Should().BeEmpty();
        await cut.Find(".sub-archivo [data-ver-original]").ClickAsync(new MouseEventArgs());
        cut.Find(".sub-archivo iframe").GetAttribute("src").Should().Be($"/documentos/{original.DocumentoId}/archivo");
    }

    [Fact]
    public async Task Gestion_mantiene_el_aviso_de_salud_las_comprobaciones_y_la_subida()
    {
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido));
        var cut = Gestion(PendienteId, new RequerimientosDoble(true, Datos()), subida);
        cut.Find(".aviso-certificado-aptitud").Should().NotBeNull();
        cut.Find("[data-subir-gestion]").HasAttribute("disabled").Should().BeTrue();
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "aptitud.pdf"));
        EscribirEmision(cut);
        await cut.Find("[data-subir-gestion]").ClickAsync(new MouseEventArgs());
        cut.Find(".sub-hecho").Should().NotBeNull();
        subida.Envios.Should().Be(1);
        subida.Recibida!.Archivos.Should().ContainSingle().Which.NombreArchivo.Should().Be("aptitud.pdf");
    }

    [Fact]
    public async Task Cambiar_de_requerimiento_con_cambios_pregunta_y_permite_seguir()
    {
        var cut = Gestion(PendienteId, new RequerimientosDoble(true, Datos()),
            new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido)));
        var navegacion = Services.GetRequiredService<NavigationManager>();
        cut.Find("textarea").Input("Pendiente de enviar");
        await cut.InvokeAsync(() => navegacion.NavigateTo($"/inbound/requerimientos?gestionar={RechazadoId}"));
        cut.WaitForAssertion(() => cut.FindAll(".modal-pie").Should().ContainSingle());
        navegacion.Uri.Should().EndWith($"?gestionar={PendienteId}");
        await Boton(cut, "Seguir editando").ClickAsync(new MouseEventArgs());
        cut.FindAll(".modal-pie").Should().BeEmpty();
        cut.Find(".aviso-certificado-aptitud").Should().NotBeNull();
    }

    [Fact]
    public void Gestion_no_ofrece_subida_si_el_identificador_no_esta_en_la_lectura()
    {
        var cut = Gestion(Guid.NewGuid(), new RequerimientosDoble(true, Datos()),
            new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido)));
        cut.FindAll(".req-barra-gestion, .sub-gestion, input[type=file], [data-subir-gestion]").Should().BeEmpty();
        cut.Find("[data-volver-requerimientos]").Should().NotBeNull();
    }

    private readonly DateOnly _vencimientoSubida = CaeManager.Domain.Common.DiaDeNegocio.Hoy().AddYears(1);

    private IRenderedComponent<Requerimientos> PrepararSubida(SubidaDoble subida, RequerimientosDoble lista)
    {
        Services.AddScoped<IRequerimientosTenantTec>(_ => lista);
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => subida);
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/inbound/requerimientos/{PendienteId}/subir");
        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, PendienteId));
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "uno.pdf"),
            InputFileContent.CreateFromText("%PDF", "dos.pdf"));
        cut.FindAll(".sub-campos input")[0].Input("2024-01-02");
        cut.FindAll(".sub-campos input")[1].Input(_vencimientoSubida.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        ConfirmarMismoDocumento(cut);
        cut.Find(".sub-comentarios textarea").Input("Dos páginas");
        return cut;
    }

    [Fact]
    public void Al_confirmar_que_son_paginas_del_mismo_documento_se_dice_de_que_Trabajador_por_su_documento()
    {
        var datos = Datos().Select(r => r.Id == PendienteId ? r with { DocumentoEntidad = "****678Z" } : r).ToList();
        var persona = datos.Single(r => r.Id == PendienteId).ReferenciaEntidad;

        var cut = PrepararSubida(new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido)), new RequerimientosDoble(true, datos));

        cut.Markup.Should().Contain($"páginas del mismo documento ({persona} · ****678Z)");
    }

    [Fact]
    public async Task Si_falla_el_foco_del_selector_se_puede_subir_el_documento()
    {
        var foco = JSInterop.SetupVoid("Blazor._internal.domWrapper.focus", _ => true);
        foco.SetException(new JSException("El elemento ya no existe"));
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido));

        var cut = PrepararSubida(subida, new RequerimientosDoble(true, Datos()));

        ((ElementReference)JSInterop.VerifyFocusAsyncInvoke(1)[0].Arguments[0]!).Id.Should().Be(cut.FindComponents<InputFile>()[0].Instance.Element!.Value.Id);
        await BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());
        cut.Find(".sub-hecho");
        subida.Envios.Should().Be(1);
    }

    [Fact]
    public async Task Una_subida_que_acaba_con_la_ficha_abierta_actualiza_la_ficha_y_la_cierra_si_ya_no_esta()
    {
        var lista = new RequerimientosDoble(true, Datos());
        Services.AddScoped<IRequerimientosTenantTec>(_ => lista);
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido)));
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/inbound/requerimientos?detalle={PendienteId}");
        var cut = Render<Requerimientos>();
        var ficha = cut.FindComponent<DetalleRequerimiento>();
        ficha.Instance.Requerimiento!.Accion.Should().Be(AccionRequerimientoTec.Subir);
        Task AcabarSubidaAsync() => cut.InvokeAsync(() => cut.FindComponent<SubirDocumento>().Instance.OnSubidaTrasCierre.InvokeAsync());

        lista.Datos = Datos().Select(r => r.Id == PendienteId
            ? r with { Estado = EstadoRequerimientoTec.PendienteDeValidar, Accion = AccionRequerimientoTec.Ninguna } : r).ToList();
        await AcabarSubidaAsync();
        ficha.Instance.Visible.Should().BeTrue();
        ficha.Instance.Requerimiento!.Accion.Should().Be(AccionRequerimientoTec.Ninguna, "no se ofrece subir otra vez lo recién entregado");

        lista.Datos = Datos().Where(r => r.Id != PendienteId).ToList();
        await AcabarSubidaAsync();
        ficha.Instance.Visible.Should().BeFalse();
    }

    [Fact]
    public async Task La_recarga_tras_el_cierre_no_lee_la_lista_si_la_pagina_ya_se_desecho()
    {
        var lista = new RequerimientosDoble(true, Datos());
        var cut = PrepararSubida(new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido)), lista);
        var recargar = cut.FindComponent<SubirDocumento>().Instance.OnSubidaTrasCierre;
        lista.Lecturas.Should().Be(1);
        await cut.InvokeAsync(() => recargar.InvokeAsync());
        lista.Lecturas.Should().Be(2);

        await DisposeComponentsAsync();
        var renders = cut.RenderCount;
        var consultas = lista.ConsultasDeDisponibilidad;
        await Renderer.Dispatcher.InvokeAsync(() => recargar.InvokeAsync());

        lista.ConsultasDeDisponibilidad.Should().Be(consultas, "el token cancelado impediría la lectura incluso si se iniciara la recarga");
        lista.Lecturas.Should().Be(2);
        cut.RenderCount.Should().Be(renders);
    }

    [Theory]
    [InlineData("Cerrar")]
    [InlineData("Más tarde")]
    [InlineData("Continuar")]
    public async Task Tras_Hecho_se_vuelve_a_la_lista_sin_preguntar(string accion)
    {
        var lista = new RequerimientosDoble(true, Datos());
        var cut = PrepararSubida(new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido)), lista);
        await BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());
        cut.Find(".sub-hecho");

        var boton = accion == "Cerrar" ? cut.Find(".drawer-cerrar") : BotonDelDialogo(cut, accion);
        await boton.ClickAsync(new MouseEventArgs());

        cut.FindAll(".modal-pie").Should().BeEmpty();
        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith("/inbound/requerimientos");
        cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));
        lista.Lecturas.Should().Be(2);
    }

    [Fact]
    public async Task Volver_a_la_lista_mientras_se_recarga_al_cerrar_Hecho_no_inicia_otra_lectura()
    {
        var lista = new RequerimientosDoble(true, Datos());
        var cut = PrepararSubida(new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido)), lista);
        await BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());
        cut.Find(".sub-hecho");

        var lectura = new TaskCompletionSource<IReadOnlyList<RequerimientoTec>>(TaskCreationOptions.RunContinuationsAsynchronously);
        lista.Lectura = lectura.Task;
        var cierre = cut.Find(".drawer-cerrar").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => lista.Lecturas.Should().Be(2));
        cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));
        lectura.SetResult(lista.Datos);
        await cierre;

        lista.Lecturas.Should().Be(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cerrar_con_cambios_pregunta_una_vez_y_solo_descartar_vacia_el_formulario(bool descartar)
    {
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido));
        var cut = PrepararSubida(subida, new RequerimientosDoble(true, Datos()));
        var navegacion = Services.GetRequiredService<NavigationManager>();
        var origen = navegacion.Uri;
        var panel = cut.FindComponent<SubirDocumento>().FindComponent<DrawerFormulario>().Instance;
        var entradas = cut.FindComponents<InputFile>().Select(c => c.Instance).ToArray();

        await cut.Find(".drawer-cerrar").ClickAsync(new MouseEventArgs());
        cut.FindAll(".modal-pie").Should().ContainSingle();
        await Boton(cut, descartar ? "Descartar cambios" : "Seguir editando").ClickAsync(new MouseEventArgs());
        cut.FindAll(".modal-pie").Should().BeEmpty();

        if (descartar)
        {
            navegacion.Uri.Should().EndWith("/inbound/requerimientos");
            cut.FindComponent<SubirDocumento>().FindComponent<DrawerFormulario>().Instance.Should().BeSameAs(panel);
            panel.HayCambios().Should().BeFalse();
            cut.FindComponents<InputFile>().Select(c => c.Instance).Should().HaveCount(2).And.NotIntersectWith(entradas);
            cut.FindAll(".sub-archivos li").Should().BeEmpty();
            subida.Envios.Should().Be(0);
            return;
        }

        navegacion.Uri.Should().Be(origen);
        await BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());
        cut.Find(".sub-hecho");
        subida.Envios.Should().Be(1);
        subida.Recibida!.Archivos.Select(a => a.NombreArchivo).Should().Equal("uno.pdf", "dos.pdf");
        subida.Recibida.Emision.Should().Be(new DateOnly(2024, 1, 2));
        subida.Recibida.Vencimiento.Should().Be(_vencimientoSubida);
        subida.Recibida.Comentarios.Should().Be("Dos páginas");
    }

    [Fact]
    public async Task Si_otro_aviso_detiene_el_cierre_tras_descartar_se_puede_subir_un_archivo_nuevo()
    {
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido));
        var cut = PrepararSubida(subida, new RequerimientosDoble(true, Datos()));
        var navegacion = Services.GetRequiredService<NavigationManager>();
        var origen = navegacion.Uri;
        using var bloqueo = navegacion.RegisterLocationChangingHandler(contexto =>
        {
            contexto.PreventNavigation();
            return ValueTask.CompletedTask;
        });

        await cut.Find(".drawer-cerrar").ClickAsync(new MouseEventArgs());
        await Boton(cut, "Descartar cambios").ClickAsync(new MouseEventArgs());
        navegacion.Uri.Should().Be(origen);
        BotonDelDialogo(cut, "Subir documento").HasAttribute("disabled").Should().BeTrue();

        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "nuevo.pdf"));
        BotonDelDialogo(cut, "Subir documento").GetAttribute("title").Should().Be("Indica la fecha de emisión del documento.",
            "la fecha descartada no vuelve");
        EscribirEmision(cut, "2024-03-04");
        await BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());
        cut.Find(".sub-hecho");
        subida.Recibida!.Archivos.Should().ContainSingle().Which.NombreArchivo.Should().Be("nuevo.pdf");
        subida.Recibida.Emision.Should().Be(new DateOnly(2024, 3, 4));
        subida.Recibida.Vencimiento.Should().BeNull();
        subida.Recibida.Comentarios.Should().BeNull();
    }

    [Fact]
    public async Task Atras_y_salir_descartando_reanuda_el_recorrido_una_vez_sin_navegar_por_su_cuenta()
    {
        var cut = PrepararSubida(new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido)),
            new RequerimientosDoble(true, Datos()));
        var navegacion = Services.GetRequiredService<NavigationManager>();
        var origen = navegacion.Uri;
        var salida = JSInterop.Invocations["talvegAvisoSalida.conectar"].Select(i => i.Arguments[0])
            .OfType<DotNetObjectReference<SalidaDelNavegador>>().Last().Value;

        var consulta = await cut.InvokeAsync(() => salida.ConsultarSalida(navegacion.BaseUri + "inbound/requerimientos", true));
        consulta.Should().Be(ResultadoConsultaSalida.Detenida);
        await Boton(cut, "Salir y descartar").ClickAsync(new MouseEventArgs());

        JSInterop.Invocations["talvegAvisoSalida.reanudar"].Should().ContainSingle();
        navegacion.Uri.Should().Be(origen);
        cut.FindAll(".modal-pie").Should().BeEmpty();
    }

    [Fact]
    public async Task Salir_y_descartar_por_navegacion_durante_la_subida_cambia_el_panel_sin_anunciar_Guardado_y_recarga_una_vez()
    {
        var pendiente = new TaskCompletionSource<RespuestaSubidaTec>(TaskCreationOptions.RunContinuationsAsynchronously);
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Error)) { EnCurso = pendiente.Task };
        var lista = new RequerimientosDoble(true, Datos());
        var cut = PrepararSubida(subida, lista);
        var navegacion = Services.GetRequiredService<NavigationManager>();
        var origen = navegacion.Uri;
        var panel = cut.FindComponent<SubirDocumento>().FindComponent<DrawerFormulario>().Instance;

        var envio = BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() =>
        {
            subida.Envios.Should().Be(1);
            cut.FindComponent<SubirDocumento>().FindComponent<BotonConEspera>().Instance.Guardando.Should().BeTrue();
        });

        await cut.InvokeAsync(() => navegacion.NavigateTo("/inbound/requerimientos"));
        cut.WaitForAssertion(() => cut.FindAll(".modal-pie").Should().ContainSingle());
        navegacion.Uri.Should().Be(origen);
        await Boton(cut, "Salir y descartar").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => navegacion.Uri.Should().EndWith("/inbound/requerimientos"));
        cut.FindAll(".modal-pie").Should().BeEmpty();

        // Antes de que el Router cambie el requerimiento, el propio descarte ya debe haber sustituido el panel.
        var nuevo = cut.FindComponent<SubirDocumento>().FindComponent<DrawerFormulario>();
        nuevo.Instance.Should().NotBeSameAs(panel);
        var boton = nuevo.FindComponent<BotonConEspera>().Find(".boton-espera");
        boton.GetAttribute("data-estado").Should().Be("reposo");
        boton.TextContent.Should().NotContain("Guardado");
        lista.Lecturas.Should().Be(1);

        pendiente.SetResult(new RespuestaSubidaTec(ResultadoSubidaTec.Subido));
        await envio;
        cut.WaitForAssertion(() => lista.Lecturas.Should().Be(2));
        cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));
        lista.Lecturas.Should().Be(2, "al llegar la ruta de la lista no debe repetirse la recarga");
        cut.FindAll(".modal-pie").Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    public async Task SubirDocumento_ignora_el_doble_clic_y_recarga_sin_aplicar_la_respuesta_a_otro_formulario(
        bool navegar, bool volver, bool cerrar)
    {
        var pendiente = new TaskCompletionSource<RespuestaSubidaTec>(TaskCreationOptions.RunContinuationsAsynchronously);
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Error)) { EnCurso = pendiente.Task };
        var lista = new RequerimientosDoble(true, Datos());
        Services.AddScoped<IRequerimientosTenantTec>(_ => lista);
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => subida);
        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, PendienteId));
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "uno.pdf"),
            InputFileContent.CreateFromText("%PDF", "dos.pdf"));
        EscribirEmision(cut);
        ConfirmarMismoDocumento(cut);

        var guardar = cut.FindComponent<SubirDocumento>().FindComponent<DrawerFormulario>().Instance.OnGuardar;
        var envio = BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => subida.Envios.Should().Be(1));
        await cut.InvokeAsync(() => guardar.InvokeAsync()).WaitAsync(TimeSpan.FromSeconds(3));
        if (navegar)
        {
            cut.Render(p => p.Add(x => x.RequerimientoId, RechazadoId));
            if (volver)
                cut.Render(p => p.Add(x => x.RequerimientoId, PendienteId));
            // La subida en vuelo es de otra visita: bloquea con motivo y no enseña su espera como propia.
            BotonDelDialogo(cut, "Subir documento").HasAttribute("disabled").Should().BeTrue();
            BotonDelDialogo(cut, "Subir documento").GetAttribute("title").Should().Be("Espera a que termine la subida del documento anterior.");
        }

        var drawer = cut.FindComponent<SubirDocumento>().FindComponent<DrawerFormulario>();
        var navegacion = Services.GetRequiredService<NavigationManager>();
        if (cerrar)
        {
            await cut.InvokeAsync(() => drawer.Instance.VisibleChanged.InvokeAsync(false));
            navegacion.Uri.Should().EndWith("/inbound/requerimientos");
            cut.FindAll(".modal-pie").Should().BeEmpty();
            await cut.InvokeAsync(() => guardar.InvokeAsync());
            subida.Envios.Should().Be(1);
            await cut.InvokeAsync(() => navegacion.NavigateTo("/inbound/requerimientos?origen=lista"));
        }

        lista.Datos = Datos().Where(r => r.Id != PendienteId).ToArray();
        cut.Find($"tr[data-requerimiento='{PendienteId}']");
        pendiente.SetResult(new RespuestaSubidaTec(ResultadoSubidaTec.Subido, RechazadoId, "Otro pendiente"));
        await envio;
        subida.Envios.Should().Be(1);
        subida.Recibida!.RequerimientoId.Should().Be(PendienteId);
        if (navegar)
        {
            if (volver)
            {
                cut.Find(".sub-hecho").TextContent.Should().Contain("Documento subido");
                drawer.Instance.MostrarGuardar.Should().BeFalse();
                await cut.InvokeAsync(() => drawer.Instance.OnGuardar.InvokeAsync());
                subida.Envios.Should().Be(1);
            }
            else
            {
                cut.FindAll(".sub-hecho, .sub-archivos li").Should().BeEmpty();
                BotonDelDialogo(cut, "Subir documento").HasAttribute("disabled").Should().BeTrue();
            }
            await cut.InvokeAsync(() => drawer.Instance.VisibleChanged.InvokeAsync(false));
        }
        if (navegar || cerrar)
        {
            // Si se cerró, el Router aún no ha entregado el parámetro nuevo: la subida ya debe haber recargado la lista.
            cut.FindAll($"tr[data-requerimiento='{PendienteId}']").Should().BeEmpty();
            if (cerrar)
            {
                navegacion.Uri.Should().EndWith("?origen=lista");
                cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));
                lista.Lecturas.Should().Be(2);
            }
        }
        else
        {
            cut.Find(".sub-hecho").TextContent.Should().Contain("Otro pendiente");
            await cut.InvokeAsync(() => guardar.InvokeAsync());
            subida.Envios.Should().Be(1);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reabrir_A_tras_cerrar_con_la_subida_en_curso_bloquea_otro_envio_y_conserva_Hecho_si_falla_la_recarga(bool falla)
    {
        var pendiente = new TaskCompletionSource<RespuestaSubidaTec>(TaskCreationOptions.RunContinuationsAsynchronously);
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Error)) { EnCurso = pendiente.Task };
        var lista = new RequerimientosDoble(true, Datos());
        var cut = PrepararSubida(subida, lista);
        var envio = BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => subida.Envios.Should().Be(1));
        var panel = cut.FindComponent<SubirDocumento>().FindComponent<DrawerFormulario>().Instance;
        await cut.InvokeAsync(() => panel.VisibleChanged.InvokeAsync(false));
        cut.FindComponent<SubirDocumento>().FindComponent<DrawerFormulario>().Instance.Should().NotBeSameAs(panel,
            "el panel que vio la subida en curso anunciaría «Guardado» al cerrarse");
        cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));
        cut.Render(p => p.Add(x => x.RequerimientoId, PendienteId));

        var subir = BotonDelDialogo(cut, "Subir documento");
        subir.HasAttribute("disabled").Should().BeTrue();
        subir.GetAttribute("title").Should().Be("Espera a que termine la subida del documento anterior.");
        lista.Lecturas.Should().Be(1);
        if (falla)
            lista.Lectura = Task.FromException<IReadOnlyList<RequerimientoTec>>(new IOException("Error de lectura"));
        var nuevo = new OriginalParaCorreccionTec(Guid.NewGuid(), Guid.NewGuid());
        lista.Datos = Datos().Select(r => r.Id == PendienteId ? r with { Original = nuevo, Vigencias = 1 } : r).ToList();
        pendiente.SetResult(new RespuestaSubidaTec(ResultadoSubidaTec.Subido));
        await envio;

        if (falla)
        {
            cut.Find(".sub-hecho").TextContent.Should().Contain("Documento subido");
            var reabierto = cut.FindComponent<SubirDocumento>().FindComponent<DrawerFormulario>().Instance;
            reabierto.MostrarGuardar.Should().BeFalse();
            await cut.InvokeAsync(() => reabierto.OnGuardar.InvokeAsync());
        }
        else
        {
            cut.FindAll(".sub-hecho").Should().BeEmpty();
            // Se reabrió antes de terminar: partía del original que la propia subida acaba de sustituir.
            var bloqueado = BotonDelDialogo(cut, "Subir documento");
            bloqueado.HasAttribute("disabled").Should().BeTrue();
            bloqueado.GetAttribute("title").Should().Be("Cierra este formulario y ábrelo de nuevo desde la lista actualizada.");
        }
        subida.Envios.Should().Be(1);
        lista.Lecturas.Should().Be(2);
        if (falla)
            return;

        cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));
        cut.Render(p => p.Add(x => x.RequerimientoId, PendienteId));
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "tres.pdf"));
        EscribirEmision(cut);
        BotonDelDialogo(cut, "Subir documento").HasAttribute("disabled").Should().BeFalse();
        await BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());
        subida.Envios.Should().Be(2);
        subida.Recibida!.Original.Should().Be(nuevo, "se envía el original de la lista releída");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_A_termina_en_B_al_volver_a_A_se_ve_Hecho_y_al_volver_a_la_lista_se_recarga_una_vez(bool volverA)
    {
        var pendiente = new TaskCompletionSource<RespuestaSubidaTec>(TaskCreationOptions.RunContinuationsAsynchronously);
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Error)) { EnCurso = pendiente.Task };
        var lista = new RequerimientosDoble(true, Datos());
        Services.AddScoped<IRequerimientosTenantTec>(_ => lista);
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => subida);
        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, PendienteId));
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "uno.pdf"));
        EscribirEmision(cut);
        var envio = BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => subida.Envios.Should().Be(1));
        cut.Render(p => p.Add(x => x.RequerimientoId, RechazadoId));

        pendiente.SetResult(new RespuestaSubidaTec(ResultadoSubidaTec.Subido));
        await envio;
        cut.FindAll(".sub-hecho").Should().BeEmpty();
        if (volverA)
        {
            cut.Render(p => p.Add(x => x.RequerimientoId, PendienteId));
            cut.Find(".sub-hecho").TextContent.Should().Contain("Documento subido");
        }

        lista.Datos = Datos().Where(r => r.Id != PendienteId).ToArray();
        cut.Find($"tr[data-requerimiento='{PendienteId}']");
        cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));
        cut.WaitForAssertion(() => cut.FindAll($"tr[data-requerimiento='{PendienteId}']").Should().BeEmpty());
        cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));
        lista.Lecturas.Should().Be(2, "solo se lee al abrir y al volver a la lista");
    }

    [Fact]
    public void SubirDocumento_un_formato_no_admitido_se_marca_en_la_comprobacion_al_momento_y_no_deja_subir()
    {
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido));
        Services.AddScoped<IRequerimientosTenantTec>(_ => new RequerimientosDoble(true, Datos()));
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => subida);
        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, PendienteId));

        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("zip", "datos.zip"));
        EscribirEmision(cut);

        cut.Find("[role=dialog]").TextContent.Should().Contain("Formato no admitido: ZIP");
        BotonDelDialogo(cut, "Subir documento").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public void SubirDocumento_solo_ofrece_los_formatos_que_acepta_el_backend_y_la_camara_solo_JPG_o_PNG()
    {
        Services.AddScoped<IRequerimientosTenantTec>(_ => new RequerimientosDoble(true, Datos()));
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido)));
        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, PendienteId));

        // ValidadorFirmaArchivo y ConversorArchivosPdf solo aceptan PDF, DOCX, JPG y PNG: la pantalla no ofrece nada más.
        var selectores = cut.Find("[role=dialog]").QuerySelectorAll("input[type=file]").Select(i => i.GetAttribute("accept")).ToList();
        selectores.Should().Equal(".pdf,.docx,.jpg,.jpeg,.png", "image/jpeg,image/png");
        cut.Find("[role=dialog]").TextContent.Should().NotContain("HEIC");
    }

    [Theory]
    [InlineData("contrato.doc", "DOC")]
    [InlineData("IMG_0001.heic", "HEIC")]
    public void SubirDocumento_un_Word_antiguo_o_una_foto_HEIC_no_se_admite_porque_el_backend_no_los_acepta(string archivo, string formato)
    {
        Services.AddScoped<IRequerimientosTenantTec>(_ => new RequerimientosDoble(true, Datos()));
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido)));
        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, PendienteId));

        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("contenido", archivo));
        EscribirEmision(cut);

        cut.Find("[role=dialog]").TextContent.Should().Contain($"Formato no admitido: {formato}");
        BotonDelDialogo(cut, "Subir documento").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public void SubirDocumento_un_error_con_motivo_del_servidor_pinta_ese_motivo_y_no_el_generico()
    {
        const string motivo = "Falta el tipo de documento \"Aptitud médica\" en tu catálogo y crearlo a mano no serviría para subirlo. Pregunta al Cliente cómo entregarlo.";
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Error, Mensaje: motivo));
        Services.AddScoped<IRequerimientosTenantTec>(_ => new RequerimientosDoble(true, Datos()));
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => subida);
        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, PendienteId));
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "aptitud.pdf"));
        EscribirEmision(cut);

        BotonDelDialogo(cut, "Subir documento").Click();

        var aviso = cut.Find("[role=dialog] [role=alert]").TextContent;
        aviso.Should().Contain(motivo);
        aviso.Should().NotContain("Inténtalo de nuevo");
    }

    [Fact]
    public async Task SubirDocumento_si_se_cierra_durante_el_envio_y_la_lista_esta_obsoleta_la_relee_al_responder()
    {
        var pendiente = new TaskCompletionSource<RespuestaSubidaTec>(TaskCreationOptions.RunContinuationsAsynchronously);
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Error)) { EnCurso = pendiente.Task };
        var lista = new RequerimientosDoble(true, Datos());
        var cut = PrepararSubida(subida, lista);
        var envio = BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => subida.Envios.Should().Be(1));
        cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));
        lista.Lecturas.Should().Be(1);

        pendiente.SetResult(new RespuestaSubidaTec(ResultadoSubidaTec.Error, ListaObsoleta: true));
        await envio;

        cut.WaitForAssertion(() => lista.Lecturas.Should().Be(2));
    }

    [Fact]
    public async Task SubirDocumento_el_recorrido_abrir_refrescar_fallar_cerrar_reabrir_y_reenviar_usa_siempre_lo_que_se_ve()
    {
        var visto = new OriginalParaCorreccionTec(Guid.NewGuid(), Guid.NewGuid());
        IReadOnlyList<RequerimientoTec> Con(OriginalParaCorreccionTec? original, int vigencias) =>
            Datos().Select(r => r.Id == RechazadoId ? r with { Original = original, Vigencias = vigencias } : r).ToList();
        var lista = new RequerimientosDoble(true, Con(visto, 1));
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Error, ListaObsoleta: true));
        Services.AddScoped<IRequerimientosTenantTec>(_ => lista);
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => subida);
        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, RechazadoId));

        // Refrescar con el formulario abierto no cambia lo que se envía, y el fallo lo bloquea.
        lista.Datos = Con(visto with { Version = Guid.NewGuid() }, 1);
        await cut.InvokeAsync(() => cut.FindComponent<SubirDocumento>().Instance.OnSubidaTrasCierre.InvokeAsync());
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "uno.pdf"));
        EscribirEmision(cut);
        BotonDelDialogo(cut, "Subir documento").Click();
        subida.Recibida!.Original.Should().Be(visto);
        subida.Recibida.EsperabaAlta.Should().BeFalse();
        BotonDelDialogo(cut, "Subir documento").HasAttribute("disabled").Should().BeTrue();

        // Cerrar relee la lista, y se vuelve a abrir antes de que termine la lectura.
        var recarga = new TaskCompletionSource<IReadOnlyList<RequerimientoTec>>();
        lista.Lectura = recarga.Task;
        cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));
        cut.Render(p => p.Add(x => x.RequerimientoId, RechazadoId));
        cut.FindAll("[role=dialog] .sub-datos").Should().BeEmpty("control: la lista todavía se está leyendo");
        await cut.InvokeAsync(() => recarga.SetResult(Con(null, 0)));
        cut.WaitForAssertion(() => cut.Find("[role=dialog] .sub-datos"));

        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "uno.pdf"));
        EscribirEmision(cut);
        BotonDelDialogo(cut, "Subir documento").HasAttribute("disabled").Should().BeFalse();
        BotonDelDialogo(cut, "Subir documento").Click();
        subida.Envios.Should().Be(2);
        subida.Recibida!.Original.Should().BeNull("se envía lo que enseña la fila releída, no la anterior");
        subida.Recibida.EsperabaAlta.Should().BeTrue();
    }

    [Fact]
    public async Task SubirDocumento_reabierto_durante_el_envio_pide_volver_a_abrirlo_si_el_original_ha_cambiado()
    {
        var pendiente = new TaskCompletionSource<RespuestaSubidaTec>(TaskCreationOptions.RunContinuationsAsynchronously);
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Error)) { EnCurso = pendiente.Task };
        var lista = new RequerimientosDoble(true, Datos());
        var cut = PrepararSubida(subida, lista);
        var envio = BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => subida.Envios.Should().Be(1));
        var id = cut.FindComponent<SubirDocumento>().Instance.Requerimiento!.Id;
        await cut.InvokeAsync(() => cut.FindComponent<SubirDocumento>().FindComponent<DrawerFormulario>().Instance.VisibleChanged.InvokeAsync(false));
        cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));
        cut.Render(p => p.Add(x => x.RequerimientoId, id));

        pendiente.SetResult(new RespuestaSubidaTec(ResultadoSubidaTec.Error, ListaObsoleta: true));
        await envio;

        cut.WaitForAssertion(() => BotonDelDialogo(cut, "Subir documento").GetAttribute("title").Should().Contain("ábrelo de nuevo desde la lista actualizada"));
        cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));
        cut.Render(p => p.Add(x => x.RequerimientoId, id));
        BotonDelDialogo(cut, "Subir documento").GetAttribute("title").Should().NotContain("ábrelo de nuevo");
    }

    [Theory]
    [InlineData(ResultadoSubidaTec.Error)]
    [InlineData(ResultadoSubidaTec.Subido)]
    public async Task SubirDocumento_con_otro_requerimiento_abierto_relee_la_lista_al_cerrarlo_y_no_al_responder(ResultadoSubidaTec resultado)
    {
        var pendiente = new TaskCompletionSource<RespuestaSubidaTec>(TaskCreationOptions.RunContinuationsAsynchronously);
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Error)) { EnCurso = pendiente.Task };
        var lista = new RequerimientosDoble(true, Datos());
        var cut = PrepararSubida(subida, lista);
        var envio = BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => subida.Envios.Should().Be(1));
        await cut.InvokeAsync(() => cut.FindComponent<SubirDocumento>().FindComponent<DrawerFormulario>().Instance.VisibleChanged.InvokeAsync(false));
        cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));
        cut.Render(p => p.Add(x => x.RequerimientoId, RechazadoId));
        cut.Find(".sub-comentarios textarea").Input("Corregido");
        var recarga = new TaskCompletionSource<IReadOnlyList<RequerimientoTec>>();
        lista.Lectura = recarga.Task;

        pendiente.SetResult(new RespuestaSubidaTec(resultado, ListaObsoleta: resultado == ResultadoSubidaTec.Error));
        cut.WaitForAssertion(() => BotonDelDialogo(cut, "Subir documento").GetAttribute("title").Should().NotContain("subida del documento anterior"));

        lista.Lecturas.Should().Be(1);
        cut.Find(".sub-comentarios textarea").GetAttribute("value").Should().Be("Corregido", "el formulario sigue abierto");
        cut.FindAll(".sub-hecho").Should().BeEmpty();

        cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));
        cut.WaitForAssertion(() => lista.Lecturas.Should().Be(2));
        recarga.SetResult(Datos());
        await envio;
    }

    private static readonly RespuestaSubidaTec SinPermiso =
        new(ResultadoSubidaTec.Error, Mensaje: "Tu usuario no puede subir documentos.", ListaObsoleta: true, SinPermiso: true);

    [Fact]
    public async Task SubirDocumento_sin_permiso_retira_la_fila_si_la_relectura_falla_y_conserva_el_motivo()
    {
        var lista = new RequerimientosDoble(true, Datos());
        var cut = PrepararSubida(new SubidaDoble(true, SinPermiso), lista);
        lista.Lectura = Task.FromException<IReadOnlyList<RequerimientoTec>>(new IOException("Error de lectura"));

        await BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.FindAll(".sub-datos").Should().BeEmpty());
        lista.Lecturas.Should().Be(2);
        cut.Find("[role=dialog]").TextContent.Should().Contain("No se han podido cargar los datos").And.Contain(SinPermiso.Mensaje!);
        cut.Markup.Should().NotContain("Luis Gómez Ara");

        lista.Lectura = null;
        cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().NotBeEmpty("al volver a la lista se lee otra vez"));
    }

    [Theory]
    [InlineData(true, "denegada")]
    [InlineData(true, "fallida")]
    [InlineData(false, "denegada")]
    [InlineData(false, "fallida")]
    public async Task SubirDocumento_sin_permiso_con_otro_requerimiento_abierto_relee_la_lista_al_responder(bool cerrando, string relectura)
    {
        var pendiente = new TaskCompletionSource<RespuestaSubidaTec>(TaskCreationOptions.RunContinuationsAsynchronously);
        var subida = new SubidaDoble(true, SinPermiso) { EnCurso = pendiente.Task };
        var lista = new RequerimientosDoble(true, Datos());
        var cut = PrepararSubida(subida, lista);
        var envio = BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => subida.Envios.Should().Be(1));
        if (cerrando)
        {
            await cut.InvokeAsync(() => cut.FindComponent<SubirDocumento>().FindComponent<DrawerFormulario>().Instance.VisibleChanged.InvokeAsync(false));
            cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));
        }
        cut.Render(p => p.Add(x => x.RequerimientoId, RechazadoId));
        cut.FindAll(".sub-datos").Should().ContainSingle("control: el otro formulario está abierto");
        Exception fallo = relectura == "denegada" ? new AccesoListadoDenegadoException() : new IOException("Error de lectura");
        lista.Lectura = Task.FromException<IReadOnlyList<RequerimientoTec>>(fallo);

        pendiente.SetResult(SinPermiso);
        await envio;

        cut.WaitForAssertion(() => lista.Lecturas.Should().Be(2));
        cut.WaitForAssertion(() => cut.FindAll(".sub-datos").Should().BeEmpty());
        cut.Markup.Should().NotContain("Luis Gómez Ara");
        cut.FindAll("[role=dialog]").Should().HaveCount(relectura == "denegada" ? 0 : 1);
        cut.Markup.Should().NotContain(SinPermiso.Mensaje!, "ese motivo es de la subida del otro requerimiento");
    }

    [Theory]
    [InlineData(true, ResultadoSubidaTec.Subido)]
    [InlineData(true, ResultadoSubidaTec.Error)]
    [InlineData(false, ResultadoSubidaTec.Subido)]
    [InlineData(false, ResultadoSubidaTec.Error)]
    public async Task SubirDocumento_si_la_relectura_confirma_el_permiso_el_otro_requerimiento_conserva_lo_escrito_y_se_puede_subir(
        bool cerrando, ResultadoSubidaTec resultado)
    {
        var pendiente = new TaskCompletionSource<RespuestaSubidaTec>(TaskCreationOptions.RunContinuationsAsynchronously);
        var subida = new SubidaDoble(true, SinPermiso) { EnCurso = pendiente.Task };
        var lista = new RequerimientosDoble(true, Datos());
        var cut = PrepararSubida(subida, lista);
        var envio = BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => subida.Envios.Should().Be(1));
        if (cerrando)
        {
            await cut.InvokeAsync(() => cut.FindComponent<SubirDocumento>().FindComponent<DrawerFormulario>().Instance.VisibleChanged.InvokeAsync(false));
            cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));
        }
        cut.Render(p => p.Add(x => x.RequerimientoId, RechazadoId));
        EscribirEmision(cut, "2024-03-04");
        cut.Find(".sub-comentarios textarea").Input("Corregido");

        pendiente.SetResult(new RespuestaSubidaTec(resultado, ListaObsoleta: resultado == ResultadoSubidaTec.Error, SinPermiso: true));
        await envio;

        cut.WaitForAssertion(() => lista.Lecturas.Should().Be(2, "el permiso se comprueba al responder"));
        cut.WaitForAssertion(() => cut.Find(".sub-comentarios textarea").GetAttribute("value").Should().Be("Corregido"));

        // La fecha también sigue puesta: solo falta el archivo para poder subirlo.
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "corregido.pdf"));
        BotonDelDialogo(cut, "Subir documento").HasAttribute("disabled").Should().BeFalse();
        await BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());

        subida.Envios.Should().Be(2);
        subida.Recibida!.RequerimientoId.Should().Be(RechazadoId);
        subida.Recibida.Emision.Should().Be(new DateOnly(2024, 3, 4));
        subida.Recibida.Comentarios.Should().Be("Corregido");
    }

    [Fact]
    public async Task SubirDocumento_una_lectura_anterior_a_la_respuesta_sin_permiso_no_devuelve_los_datos()
    {
        var pendiente = new TaskCompletionSource<RespuestaSubidaTec>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lista = new RequerimientosDoble(true, Datos());
        var cut = PrepararSubida(new SubidaDoble(true, SinPermiso) { EnCurso = pendiente.Task }, lista);
        var panel = cut.FindComponent<SubirDocumento>().Instance;
        var envio = BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());
        cut.Render(p => p.Add(x => x.RequerimientoId, RechazadoId));

        var anterior = new TaskCompletionSource<IReadOnlyList<RequerimientoTec>>();
        lista.Lectura = anterior.Task;
        var recargaAnterior = cut.InvokeAsync(() => panel.OnSubidaTrasCierre.InvokeAsync());
        cut.WaitForAssertion(() => lista.Lecturas.Should().Be(2));
        var posterior = new TaskCompletionSource<IReadOnlyList<RequerimientoTec>>();
        lista.Lectura = posterior.Task;
        var cargas = lista.ConsultasDeDisponibilidad;
        pendiente.SetResult(SinPermiso);
        cut.WaitForAssertion(() => lista.ConsultasDeDisponibilidad.Should().Be(cargas + 1, "control: la relectura ya espera su turno"));
        lista.Lecturas.Should().Be(2);

        await cut.InvokeAsync(() => anterior.SetResult(Datos()));
        await recargaAnterior;

        cut.WaitForAssertion(() => lista.Lecturas.Should().Be(3));
        cut.FindAll(".sub-datos, tr[data-requerimiento]").Should().BeEmpty();
        cut.Markup.Should().NotContain("Luis Gómez Ara");

        await cut.InvokeAsync(() => posterior.SetException(new IOException("Error de lectura")));
        await envio;

        cut.WaitForAssertion(() => cut.Find("[role=dialog]").TextContent.Should().Contain("No se han podido cargar los datos"));
        cut.FindAll(".sub-datos, tr[data-requerimiento]").Should().BeEmpty();
        cut.Markup.Should().NotContain("Luis Gómez Ara");
    }

    [Fact]
    public async Task SubirDocumento_sin_permiso_conserva_el_motivo_si_la_relectura_ya_no_trae_el_requerimiento_y_no_lo_lleva_a_otro()
    {
        var lista = new RequerimientosDoble(true, Datos());
        var cut = PrepararSubida(new SubidaDoble(true, SinPermiso), lista);
        lista.Datos = Datos().Where(r => r.Id != PendienteId).ToList();

        await BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.FindAll(".sub-datos").Should().BeEmpty());
        cut.Find("[role=dialog] [role=alert]").TextContent.Should().Contain(SinPermiso.Mensaje!);

        cut.Render(p => p.Add(x => x.RequerimientoId, Guid.NewGuid()));
        cut.Find("[role=dialog]").TextContent.Should().NotContain(SinPermiso.Mensaje!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SubirDocumento_si_el_permiso_falta_despues_de_guardar_enseña_Hecho_y_no_conserva_la_lista_si_la_relectura_falla(bool cerrando)
    {
        var lista = new RequerimientosDoble(true, Datos());
        var cut = PrepararSubida(new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido, SinPermiso: true)), lista);
        lista.Lectura = Task.FromException<IReadOnlyList<RequerimientoTec>>(new IOException("Error de lectura"));

        await BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());

        cut.Find(".sub-hecho").TextContent.Should().Contain("Documento subido");
        lista.Lecturas.Should().Be(1);

        if (cerrando)
        {
            await BotonDelDialogo(cut, "Continuar").ClickAsync(new MouseEventArgs());
            cut.WaitForAssertion(() => lista.Lecturas.Should().Be(2));
            // Antes de abrir otro, que también relee: el propio cierre ya ha retirado los datos.
            cut.FindAll(".sub-datos, .sub-hecho").Should().BeEmpty();
            cut.Markup.Should().NotContain("Luis Gómez Ara");
        }
        cut.Render(p => p.Add(x => x.RequerimientoId, RechazadoId));

        cut.WaitForAssertion(() => cut.Find("[role=dialog]").TextContent.Should().Contain("No se han podido cargar los datos"));
        cut.FindAll(".sub-datos").Should().BeEmpty();
        cut.Markup.Should().NotContain("Luis Gómez Ara");

        // Una lectura correcta confirma el acceso: el otro requerimiento se puede volver a abrir.
        lista.Lectura = null;
        cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().NotBeEmpty());
        cut.Render(p => p.Add(x => x.RequerimientoId, RechazadoId));
        cut.FindAll(".sub-datos").Should().ContainSingle();
    }

    [Fact]
    public async Task SubirDocumento_envia_el_original_que_se_veia_al_abrir_aunque_la_lista_se_relea_con_el_formulario_abierto()
    {
        var visto = new OriginalParaCorreccionTec(Guid.NewGuid(), Guid.NewGuid());
        var rechazado = visto with { Rechazo = new(Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow, false, null) };
        IReadOnlyList<RequerimientoTec> Con(OriginalParaCorreccionTec original) =>
            Datos().Select(r => r.Id == RechazadoId ? r with { Original = original } : r).ToList();
        var lista = new RequerimientosDoble(true, Con(visto));
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Error));
        Services.AddScoped<IRequerimientosTenantTec>(_ => lista);
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => subida);
        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, RechazadoId));

        lista.Datos = Con(rechazado);
        await cut.InvokeAsync(() => cut.FindComponent<SubirDocumento>().Instance.OnSubidaTrasCierre.InvokeAsync());
        cut.FindComponent<SubirDocumento>().Instance.Requerimiento!.Original.Should().Be(rechazado, "control: la lista se ha releído");
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "uno.pdf"));
        EscribirEmision(cut);
        BotonDelDialogo(cut, "Subir documento").Click();
        subida.Recibida!.Original.Should().Be(visto);

        cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));
        cut.Render(p => p.Add(x => x.RequerimientoId, RechazadoId));
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "uno.pdf"));
        EscribirEmision(cut);
        BotonDelDialogo(cut, "Subir documento").Click();
        subida.Recibida!.Original.Should().Be(rechazado, "al volver a abrir se parte de lo que enseña la fila");
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public void SubirDocumento_al_cerrar_tras_un_error_solo_relee_la_lista_si_el_original_ha_cambiado(bool listaObsoleta, int lecturas)
    {
        var lista = new RequerimientosDoble(true, Datos());
        Services.AddScoped<IRequerimientosTenantTec>(_ => lista);
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => new SubidaDoble(true,
            new RespuestaSubidaTec(ResultadoSubidaTec.Error, Mensaje: "El documento ha cambiado.", ListaObsoleta: listaObsoleta)));
        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, PendienteId));
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "aptitud.pdf"));
        EscribirEmision(cut);
        BotonDelDialogo(cut, "Subir documento").Click();
        cut.Find("[role=dialog] [role=alert]").TextContent.Should().Contain("El documento ha cambiado.");
        lista.Lecturas.Should().Be(1, "el formulario abierto no pierde lo escrito");
        BotonDelDialogo(cut, "Subir documento").HasAttribute("disabled").Should().Be(listaObsoleta, "repetir con el mismo original fallaría siempre");
        if (listaObsoleta)
            BotonDelDialogo(cut, "Subir documento").GetAttribute("title").Should().Contain("ábrelo de nuevo desde la lista actualizada");

        cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));

        cut.WaitForAssertion(() => lista.Lecturas.Should().Be(lecturas));
        cut.Render(p => p.Add(x => x.RequerimientoId, PendienteId));
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "aptitud.pdf"));
        EscribirEmision(cut);
        BotonDelDialogo(cut, "Subir documento").HasAttribute("disabled").Should().BeFalse("al volver a abrir se puede subir");
        cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));
        lista.Lecturas.Should().Be(lecturas, "la recarga se hace una sola vez");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SubirDocumento_sin_fecha_de_emision_lo_dice_antes_de_subir_y_no_envia_nada(bool renovacion)
    {
        var id = renovacion ? RechazadoId : PendienteId;
        var original = renovacion ? new OriginalParaCorreccionTec(Guid.NewGuid(), Guid.NewGuid()) : null;
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido));
        Services.AddScoped<IRequerimientosTenantTec>(_ => new RequerimientosDoble(true,
            Datos().Select(r => r.Id == id ? r with { Original = original } : r).ToList()));
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => subida);
        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, id));
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "aptitud.pdf"));

        const string falta = "Indica la fecha de emisión del documento.";
        async Task ComprobarBloqueo()
        {
            cut.Find(".sub-comprobaciones").TextContent.Should().Contain(falta);
            BotonDelDialogo(cut, "Subir documento").HasAttribute("disabled").Should().BeTrue();
            BotonDelDialogo(cut, "Subir documento").GetAttribute("title").Should().Be(falta);
            await cut.InvokeAsync(() => cut.FindComponent<SubirDocumento>().FindComponent<DrawerFormulario>().Instance.OnGuardar.InvokeAsync());
            subida.Envios.Should().Be(0);
        }

        await ComprobarBloqueo();
        // Borrada o ilegible: en ningún caso se queda la fecha anterior. La máscara del kit lee este
        // año de cinco cifras como una fecha imposible.
        foreach (var invalida in new[] { "", "10000-01-01" })
        {
            EscribirEmision(cut);
            cut.Find(".sub-comprobaciones").TextContent.Should().NotContain(falta);
            EscribirEmision(cut, invalida);
            await ComprobarBloqueo();
        }

        EscribirEmision(cut);
        await BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());
        subida.Envios.Should().Be(1);
        subida.Recibida!.Emision.Should().Be(new DateOnly(2024, 1, 2));
        subida.Recibida.Original.Should().Be(original);
    }

    [Fact]
    public void SubirDocumento_una_emision_futura_se_marca_antes_de_subir_y_los_comentarios_tienen_el_tope_del_servidor()
    {
        using var reloj = RelojDePrueba.FijarDia();
        Services.AddScoped<IRequerimientosTenantTec>(_ => new RequerimientosDoble(true, Datos()));
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido)));
        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, PendienteId));
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "aptitud.pdf"));

        cut.FindAll("[role=dialog] .sub-campos input")[0].Input(CaeManager.Domain.Common.DiaDeNegocio.Hoy().AddDays(1).ToString("yyyy-MM-dd"));

        cut.Find("[role=dialog]").TextContent.Should().Contain("La fecha de emisión no puede ser futura.");
        BotonDelDialogo(cut, "Subir documento").HasAttribute("disabled").Should().BeTrue();
        cut.Find("[role=dialog] textarea").GetAttribute("maxlength").Should()
            .Be(CaeManager.Domain.Documentos.Documento.LongitudMaximaComentarios.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void SubirDocumento_un_error_sin_motivo_pinta_el_generico()
    {
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Error));
        Services.AddScoped<IRequerimientosTenantTec>(_ => new RequerimientosDoble(true, Datos()));
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => subida);
        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, PendienteId));
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "aptitud.pdf"));
        EscribirEmision(cut);

        BotonDelDialogo(cut, "Subir documento").Click();

        cut.Find("[role=dialog] [role=alert]").TextContent.Should().Contain("No se ha podido subir el documento. Inténtalo de nuevo.");
    }

    [Theory]
    [InlineData(EstadoEntregaTec.SinEntrega, "Ahora mismo no se entregan ni se validan.")]
    [InlineData(EstadoEntregaTec.NoDisponible, "El estado de la entrega y la validación no está disponible.")]
    public void SubirDocumento_avisa_antes_y_despues_de_guardar_el_PDF(EstadoEntregaTec entrega, string mensaje)
    {
        var fila = Datos()[0] with { Entrega = entrega };
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido));
        Services.AddScoped<IRequerimientosTenantTec>(_ => new RequerimientosDoble(true, [fila]));
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => subida);
        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, fila.Id));
        var aviso = $"Los documentos que subes para este contrato se guardan en tu organización. {mensaje}";
        cut.FindAll("[role=dialog] p[role=note]").Should().ContainSingle(nota => nota.TextContent == aviso);

        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "aptitud.pdf"));
        EscribirEmision(cut);
        BotonDelDialogo(cut, "Subir documento").HasAttribute("disabled").Should().BeFalse();
        BotonDelDialogo(cut, "Subir documento").Click();

        subida.Recibida!.RequerimientoId.Should().Be(fila.Id);
        cut.Find(".sub-hecho").TextContent.Should().Contain("Documento subido").And.Contain(aviso)
            .And.NotContain("Pendiente de validar").And.NotContain("Lo validará");
    }

    [Fact]
    public void SubirDocumento_un_PDF_se_sube_y_el_estado_hecho_dice_que_lo_validara_el_Gestor_CAE_del_Cliente_empresarial()
    {
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido, RechazadoId, "Formación en altura · Luis Gómez Ara · Planta Zaragoza Norte"));
        Services.AddScoped<IRequerimientosTenantTec>(_ => new RequerimientosDoble(true, Datos()));
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => subida);
        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, PendienteId));
        cut.Find("[role=dialog]").TextContent.Should().NotContain("se guardan en tu organización");
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "aptitud.pdf"));
        EscribirEmision(cut);

        BotonDelDialogo(cut, "Subir documento").HasAttribute("disabled").Should().BeFalse();
        BotonDelDialogo(cut, "Subir documento").Click();

        subida.Recibida.Should().NotBeNull();
        subida.Recibida!.RequerimientoId.Should().Be(PendienteId);
        subida.Recibida.Archivos.Should().ContainSingle().Which.NombreArchivo.Should().Be("aptitud.pdf");
        var dialogo = cut.Find("[role=dialog]").TextContent;
        dialogo.Should().Contain("Pendiente de validar");
        dialogo.Should().Contain("Lo validará Logística Delta Sur S.A. Consulta su estado en Requerimientos.").And.NotContain("avisaremos");
        dialogo.Should().NotContain("se guardan en tu organización");
        dialogo.Should().NotContain("Gestor CAE");
        dialogo.Should().Contain("Siguiente pendiente: Formación en altura");
        cut.Find("[role=dialog]").QuerySelectorAll("button").Select(b => b.TextContent.Trim()).Should().Contain(["Más tarde", "Continuar"]);
    }

    [Fact]
    public async Task El_refresco_que_recupera_la_lista_tras_fallar_la_recarga_no_repite_Hecho_al_reabrir()
    {
        var reloj = new RelojRefrescoManual();
        Services.AddSingleton<TimeProvider>(reloj);
        Services.AddSingleton<ITenantActual>(new TenantFijo(Guid.NewGuid()));
        JSInterop.SetupModule("./js/visibilidad-pagina.js").Setup<bool>("puedeRefrescarListado", _ => true).SetResult(true);
        var lista = new RequerimientosDoble(true, Datos());
        var cut = PrepararSubida(new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido)), lista);
        await BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());
        cut.Find(".sub-hecho");

        lista.Lectura = Task.FromException<IReadOnlyList<RequerimientoTec>>(new IOException());
        cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));
        cut.Markup.Should().Contain("No se han podido cargar los datos");
        lista.Lectura = null;
        await cut.InvokeAsync(reloj.Minuto);
        cut.Find($"tr[data-requerimiento='{PendienteId}']");

        cut.Render(p => p.Add(x => x.RequerimientoId, PendienteId));
        cut.FindAll(".sub-hecho").Should().BeEmpty();
        cut.FindComponent<InputFile>();
        lista.RefrescosSolicitados.Should().Equal(false, false, true);
    }

    [Fact]
    public async Task La_denegacion_al_continuar_retira_la_lista_y_el_cajon_sin_abrir_el_siguiente_requerimiento()
    {
        var lista = new RequerimientosDoble(true, Datos());
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido, RechazadoId, "Otro pendiente"));
        var cut = PrepararSubida(subida, lista);
        await BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());
        lista.Lectura = Task.FromException<IReadOnlyList<RequerimientoTec>>(new AccesoListadoDenegadoException());

        await BotonDelDialogo(cut, "Continuar").ClickAsync(new MouseEventArgs());

        cut.Find(".contenedor-pagina").TextContent.Should().Contain("Tu usuario no puede ver esta página");
        cut.FindAll("tbody, [role=dialog], .sub-hecho").Should().BeEmpty();
        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith($"/inbound/requerimientos/{PendienteId}/subir");
    }

    [Fact]
    public async Task Si_falla_la_recarga_al_continuar_se_conserva_Hecho_hasta_que_se_lee_la_lista()
    {
        var lista = new RequerimientosDoble(true, Datos());
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido, RechazadoId, "Otro pendiente"));
        var cut = PrepararSubida(subida, lista);
        await BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());
        var lectura = new TaskCompletionSource<IReadOnlyList<RequerimientoTec>>(TaskCreationOptions.RunContinuationsAsynchronously);
        lista.Lectura = lectura.Task;
        var continuar = BotonDelDialogo(cut, "Continuar").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => lista.Lecturas.Should().Be(2));
        lectura.SetException(new IOException("Error de lectura"));
        await continuar;

        var navegacion = Services.GetRequiredService<NavigationManager>();
        navegacion.Uri.Should().EndWith($"/inbound/requerimientos/{PendienteId}/subir");
        cut.Render(p => p.Add(x => x.RequerimientoId, RechazadoId));
        cut.Render(p => p.Add(x => x.RequerimientoId, PendienteId));
        cut.Find(".sub-hecho").TextContent.Should().Contain("Documento subido");
        lista.Lecturas.Should().Be(2);

        lista.Lectura = null;
        await BotonDelDialogo(cut, "Continuar").ClickAsync(new MouseEventArgs());
        navegacion.Uri.Should().EndWith($"/inbound/requerimientos/{RechazadoId}/subir");
        cut.Render(p => p.Add(x => x.RequerimientoId, RechazadoId));
        cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));
        lista.Lecturas.Should().Be(3);
        subida.Envios.Should().Be(1);
    }

    [Theory]
    [InlineData(AccionRequerimientoTec.Ninguna)]
    [InlineData(AccionRequerimientoTec.SubirOtro)]
    [InlineData(null)]
    public async Task Continuar_vuelve_a_la_lista_si_al_recargar_el_siguiente_ya_no_hay_que_subirlo(AccionRequerimientoTec? accion)
    {
        var lista = new RequerimientosDoble(true, Datos());
        var cut = PrepararSubida(new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido, RechazadoId, "Otro pendiente")), lista);
        await BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());
        // Otra persona lo ha resuelto mientras el aviso seguía a la vista.
        lista.Datos = accion is { } hoy
            ? [.. Datos().Select(r => r.Id == RechazadoId ? r with { Estado = EstadoRequerimientoTec.PendienteDeValidar, Accion = hoy } : r)]
            : [.. Datos().Where(r => r.Id != RechazadoId)];

        await BotonDelDialogo(cut, "Continuar").ClickAsync(new MouseEventArgs());

        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith("/inbound/requerimientos");
        // El Router entrega la ruta de la lista a la misma instancia: no se vuelve a leer.
        cut.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        lista.Lecturas.Should().Be(2);
    }

    [Fact]
    public async Task Continuar_recarga_la_lista_y_abre_el_requerimiento_que_ha_pasado_a_admitir_subida()
    {
        var actual = Datos()[0];
        var siguiente = Datos()[2] with { Estado = EstadoRequerimientoTec.PendienteDeSubir };
        var lista = new RequerimientosDoble(true, [actual, siguiente]);
        Services.AddScoped<IRequerimientosTenantTec>(_ => lista);
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => new SubidaDoble(true,
            new RespuestaSubidaTec(ResultadoSubidaTec.Subido, siguiente.Id, siguiente.Nombre)));
        // Antes de la recarga la pantalla no ofrece subir la siguiente: su «Gestionar» abre la ficha, sin «Subir documento».
        var antes = Render<Requerimientos>();
        antes.Find($"tr[data-requerimiento='{siguiente.Id}'] .req-accion button").Click();
        antes.WaitForAssertion(() => antes.Find(".req-barra-gestion").TextContent.Should().Contain(siguiente.Nombre));
        antes.Find("[data-volver-requerimientos]").GetAttribute("href").Should().Be("/inbound/requerimientos");
        antes.FindAll("[data-subir-gestion], .sub-zona").Should().BeEmpty();
        await antes.InvokeAsync(() => Services.GetRequiredService<NavigationManager>().NavigateTo("/inbound/requerimientos"));
        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, actual.Id));
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "aptitud.pdf"),
            InputFileContent.CreateFromText("%PDF", "segunda.pdf"));
        EscribirEmision(cut);
        ConfirmarMismoDocumento(cut);

        lista.Datos =
        [
            actual with { Estado = EstadoRequerimientoTec.PendienteDeValidar, Accion = AccionRequerimientoTec.Ninguna, HayDocumento = true },
            siguiente with { AdmiteSubida = true, Accion = AccionRequerimientoTec.Subir },
        ];
        await BotonDelDialogo(cut, "Subir documento").ClickAsync(new MouseEventArgs());
        cut.Find("[role=dialog]").TextContent.Should().Contain($"Siguiente pendiente: {siguiente.Nombre}");
        await BotonDelDialogo(cut, "Continuar").ClickAsync(new MouseEventArgs());

        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith($"/inbound/requerimientos/{siguiente.Id}/subir");
        // El Router entrega el nuevo parámetro a la misma instancia de la página.
        cut.Render(p => p.Add(x => x.RequerimientoId, siguiente.Id));
        cut.Find("[role=dialog]").TextContent.Should().Contain(siguiente.Nombre);
        BotonDelDialogo(cut, "Subir documento").HasAttribute("disabled").Should().BeTrue("el nuevo formulario empieza sin archivo");
    }

    [Fact]
    public void La_confirmacion_sin_siguiente_no_dice_que_no_quedan_pendientes_si_queda_un_requerimiento_no_subible()
    {
        var actual = Datos()[0];
        var pendiente = Datos()[2] with { Estado = EstadoRequerimientoTec.PendienteDeSubir };
        Services.AddScoped<IRequerimientosTenantTec>(_ => new RequerimientosDoble(true, [actual, pendiente]));
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.Subido)));
        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, actual.Id));
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "aptitud.pdf"));
        EscribirEmision(cut);

        BotonDelDialogo(cut, "Subir documento").Click();

        cut.Find($"tr[data-requerimiento='{pendiente.Id}']").TextContent.Should().Contain("Pendiente de subir");
        cut.Find("[role=dialog]").TextContent.Should().Contain("Pendiente de validar")
            .And.NotContain("Siguiente pendiente:")
            .And.NotContain("No te quedan más requerimientos pendientes de subir.");
    }

    [Fact]
    public void SubirDocumento_un_informe_con_datos_de_salud_no_se_acepta_y_dice_que_no_se_ha_guardado()
    {
        var subida = new SubidaDoble(true, new RespuestaSubidaTec(ResultadoSubidaTec.NoAceptadoPorDatosDeSalud));
        Services.AddScoped<IRequerimientosTenantTec>(_ => new RequerimientosDoble(true, Datos()));
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => subida);
        var cut = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, PendienteId));
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("informe", "informe.pdf"));
        EscribirEmision(cut);

        BotonDelDialogo(cut, "Subir documento").Click();

        var dialogo = cut.Find("[role=dialog]").TextContent;
        dialogo.Should().Contain("No aceptado: contiene datos de salud");
        dialogo.Should().Contain("informe.pdf no se ha guardado.");
        // El rechazo sale por el aviso del kit (MensajeError), no por un role="alert" escrito a mano en el cuerpo.
        cut.Find("[role=dialog] [role=alert]").TextContent.Should().Contain("informe.pdf no se ha guardado.");
    }

    // ---- Tarjetas 26 y 5 · Quién lee mis documentos ---------------------------------------------------------------------

    private sealed class QuienLeeDoble(PanoramaLecturaTec? panorama) : IQuienLeeTenantTec
    {
        public bool Disponible => true;

        public List<Guid> Revocados { get; } = [];
        public List<Guid> AutorizacionesRevocadas { get; } = [];

        public Task<RespuestaAccionTec> RevocarAutorizacionUnicaAsync(Guid consentimientoId, CancellationToken ct = default)
        {
            AutorizacionesRevocadas.Add(consentimientoId);
            return Task.FromResult<RespuestaAccionTec>(ResultadoAccionTec.Hecho);
        }

        public List<string> Versiones { get; } = [];
        public List<EmpresaAutorizanteTec> Autorizantes { get; } = [];
        public Func<Task<RespuestaAccionTec>> Conceder { get; init; } =
            () => Task.FromResult<RespuestaAccionTec>(ResultadoAccionTec.Hecho);
        public PanoramaLecturaTec? TrasConceder { get; init; }

        public Task<PanoramaLecturaTec?> ObtenerAsync(CancellationToken ct = default)
        {
            VecesObtenido++;
            return Task.FromResult(Versiones.Count == 0 ? panorama : TrasConceder ?? panorama);
        }

        public List<FiltroAperturas> Consultas { get; } = [];
        public Func<FiltroAperturas, Task<RegistroLecturaTec?>>? ConsultarRegistro { get; init; }

        public Task<RegistroLecturaTec?> RegistroAsync(FiltroAperturas filtro, CancellationToken ct = default)
        {
            Consultas.Add(filtro);
            return ConsultarRegistro?.Invoke(filtro) ?? Task.FromResult<RegistroLecturaTec?>(PaginaRegistro("Alta en la Seguridad Social"));
        }

        public bool RegistroDisponible { get; init; } = true;

        /// <summary>Lo que responde revocar; por defecto, hecho.</summary>
        public Task<RespuestaAccionTec> RespuestaRevocar { get; init; } =
            Task.FromResult<RespuestaAccionTec>(ResultadoAccionTec.Hecho);

        public int VecesObtenido { get; private set; }

        public Task<RespuestaAccionTec> ConcederAutorizacionUnicaAsync(
            string versionMostrada, EmpresaAutorizanteTec autorizanteMostrada, CancellationToken ct = default)
        {
            Versiones.Add(versionMostrada);
            Autorizantes.Add(autorizanteMostrada);
            return Conceder();
        }

        public List<(Guid TenantTce, Guid Revocacion)> Restablecidos { get; } = [];

        public Task<RespuestaAccionTec> AutorizarAsync(Guid clienteEmpresarialId, Guid revocacionId, CancellationToken ct = default)
        {
            Restablecidos.Add((clienteEmpresarialId, revocacionId));
            return Task.FromResult<RespuestaAccionTec>(ResultadoAccionTec.Hecho);
        }

        public Task<RespuestaAccionTec> RevocarAsync(Guid clienteEmpresarialId, CancellationToken ct = default)
        {
            Revocados.Add(clienteEmpresarialId);
            return RespuestaRevocar;
        }
    }

    private static readonly EmpresaAutorizanteTec EmpresaPropia = new("Montajes Moncayo S.L.", "B10380186");

    private static PanoramaLecturaTec Panorama(bool concedida = true) => new(
        new AutorizacionUnicaTec(concedida, concedida ? new DateOnly(2026, 11, 10) : null, concedida ? "Javier Lacasa" : null),
        [
            new LecturaClienteTec(OtroClienteEmpresarialId, "Logística Delta Sur S.A.", 2, ["Planta Zaragoza Norte", "Almacén Plaza"], 24, 6,
                new DateTimeOffset(2026, 11, 12, 9, 30, 0, TimeSpan.Zero), null,
                concedida ? EstadoLecturaClienteTec.Lee : EstadoLecturaClienteTec.SinAutorizacion),
            new LecturaClienteTec(ClienteRevocadoId, "Frío Industrial Cierzo S.L.", 1, ["Planta Cierzo"], 3, 1, null, new DateOnly(2026, 10, 1),
                EstadoLecturaClienteTec.RevocadaPorTi, RevocacionMostradaId),
        ], TieneCuentaPropiaAdministradora: true, Autorizante: concedida ? null : EmpresaPropia);

    private static readonly Guid ClienteRevocadoId = Guid.NewGuid();
    private static readonly Guid RevocacionMostradaId = Guid.NewGuid();

    public static TheoryData<EstadoLecturaClienteTec, string> EstadosQueNoLeen => new()
    {
        { EstadoLecturaClienteTec.SinConfirmar, "Sin confirmar" },
        { EstadoLecturaClienteTec.Rechazado, "Rechazado" },
        { EstadoLecturaClienteTec.SinContratoEnVigor, "Sin contrato en vigor" },
        { EstadoLecturaClienteTec.SinAutorizacion, "Pendiente de tu autorización" },
    };

    [Theory]
    [MemberData(nameof(EstadosQueNoLeen))]
    public void QuienLee_la_etiqueta_verde_Lee_solo_sale_si_la_lectura_es_efectiva(EstadoLecturaClienteTec estado, string etiqueta)
    {
        // B-09b, ronda 1: un Cliente sin revocación no lee por eso solo; sin confirmar, rechazado, sin contrato en vigor o sin
        // la autorización única, la base no le deja leer y la pantalla no puede decir «Lee».
        Services.AddScoped<IQuienLeeTenantTec>(_ => new QuienLeeDoble(new PanoramaLecturaTec(
            new AutorizacionUnicaTec(true, new DateOnly(2026, 11, 10), "Javier Lacasa"),
            [new LecturaClienteTec(OtroClienteEmpresarialId, "Logística Delta Sur S.A.", 1, ["Planta Norte"], 4, 0, null, null, estado)],
            TieneCuentaPropiaAdministradora: true)));

        var cut = Render<QuienLeeMisDocumentos>();

        var fila = cut.Find("tbody tr");
        fila.TextContent.Should().Contain(etiqueta);
        fila.TextContent.Should().Contain("Nada por ahora");
        fila.TextContent.Should().NotContain("Documentos de la Empresa, de 4 Trabajadores");
        fila.QuerySelectorAll(".badge-exito").Should().BeEmpty("la etiqueta verde es solo para quien lee");
        fila.QuerySelectorAll("button").Should().Contain(b => b.TextContent.Trim() == "Revocar",
            "se puede revocar por adelantado a quien todavía no lee");
    }

    [Fact]
    public void QuienLee_el_dialogo_de_autorizar_solo_nombra_a_quien_leera_al_confirmar()
    {
        var sinConfirmar = Guid.NewGuid();
        var doble = new QuienLeeDoble(new PanoramaLecturaTec(
            new AutorizacionUnicaTec(false, null, null),
            [
                new LecturaClienteTec(OtroClienteEmpresarialId, "Logística Delta Sur S.A.", 1, ["Planta Norte"], 4, 0, null, null,
                    EstadoLecturaClienteTec.SinAutorizacion),
                new LecturaClienteTec(sinConfirmar, "Transportes Moncayo S.L.", 1, ["Planta Sur"], 2, 0, null, null,
                    EstadoLecturaClienteTec.SinConfirmar),
            ], TieneCuentaPropiaAdministradora: true, Autorizante: EmpresaPropia));
        Services.AddScoped<IQuienLeeTenantTec>(_ => doble);
        var cut = Render<QuienLeeMisDocumentos>();

        cut.Find(".ql-autorizacion button").Click();

        var dialogo = cut.Find("[role=dialog]").TextContent;
        dialogo.Should().Contain("Logística Delta Sur S.A.");
        dialogo.Should().NotContain("Transportes Moncayo S.L.", "sin confirmar el par no leerá aunque se autorice");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QuienLee_si_al_releer_ya_no_hay_quien_autorice_o_es_otra_Empresa_cierra_el_dialogo_abierto(bool otra)
    {
        // Mutantes: cerrarlo solo cuando la cuenta pierde el papel, o solo cuando falta la Empresa. Quedaría abierto un «Dar
        // permiso» que no hace nada o que nombra a la Empresa anterior.
        var antes = new PanoramaLecturaTec(new AutorizacionUnicaTec(false, null, null),
            [
                new LecturaClienteTec(OtroClienteEmpresarialId, "Logística Delta Sur S.A.", 0, [], 0, 0, null, null, EstadoLecturaClienteTec.SinContratoEnVigor)
                {
                    AsignacionesSinContratoVisible = [new AsignacionTec(Guid.NewGuid(), "Ana Prueba", null, "", null, true)],
                },
            ], TieneCuentaPropiaAdministradora: true, Autorizante: EmpresaPropia);
        var doble = new QuienLeeDoble(antes) { TrasConceder = antes with { Autorizante = otra ? new EmpresaAutorizanteTec("Otra razón social S.L.", "B10380194") : null } };
        Services.AddScoped<IQuienLeeTenantTec>(_ => doble);
        Services.AddScoped<IAsignacionesContratoTenantTec>(_ => new AsignacionesContratoTenantTecConBackend(null!, null!));
        var cut = Render<QuienLeeMisDocumentos>();
        cut.Find(".ql-autorizacion button").Click();
        cut.FindAll("[role=dialog]").Should().ContainSingle("control: está abierto");
        // Otra cuenta respondió mientras tanto.
        doble.Versiones.Add("otra cuenta");

        await cut.InvokeAsync(() => cut.FindComponent<AsignacionesSinContratoVisible>().Instance.AlTerminar.InvokeAsync(("Retirada", true)));

        doble.VecesObtenido.Should().Be(2, "control: ha releído");
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Fact]
    public void QuienLee_sin_permiso_para_verlo_lo_dice_y_no_promete_que_se_activara()
    {
        Services.AddScoped<IQuienLeeTenantTec>(_ => new QuienLeeDoble(null));

        var cut = Render<QuienLeeMisDocumentos>();

        cut.Markup.Should().Contain("No tienes permiso para ver quién lee tus documentos");
        cut.Markup.Should().NotContain("se activará");
        cut.FindAll("table").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void QuienLee_sin_contratos_solo_la_cuenta_propia_puede_confirmar_la_revocacion_del_consentimiento_visto(bool propia)
    {
        var id = Guid.NewGuid();
        var doble = new QuienLeeDoble(new PanoramaLecturaTec(
            new AutorizacionUnicaTec(true, new DateOnly(2026, 11, 10), null, id), [], TieneCuentaPropiaAdministradora: propia));
        Services.AddScoped<IQuienLeeTenantTec>(_ => doble);
        var cut = Render<QuienLeeMisDocumentos>();
        var boton = cut.FindAll("button").SingleOrDefault(b => b.TextContent.Trim() == "Revocar la autorización única");
        if (!propia)
        {
            boton.Should().BeNull();
            return;
        }

        boton!.Click();
        doble.AutorizacionesRevocadas.Should().BeEmpty();
        cut.Find("[role=dialog] .boton-destructivo, [role=alertdialog] .boton-destructivo").Click();
        doble.AutorizacionesRevocadas.Should().Equal(id);
        doble.Revocados.Should().BeEmpty();
        doble.VecesObtenido.Should().Be(2);
    }

    [Fact]
    public async Task QuienLee_al_cerrar_durante_el_envio_no_se_abre_otro_dialogo_con_el_error_de_la_primera_fila()
    {
        var pendiente = new TaskCompletionSource<RespuestaAccionTec>(TaskCreationOptions.RunContinuationsAsynchronously);
        var panorama = Panorama() with
        {
            Autorizacion = new AutorizacionUnicaTec(true, new DateOnly(2026, 11, 10), null, Guid.NewGuid()),
        };
        var doble = new QuienLeeDoble(panorama) { RespuestaRevocar = pendiente.Task };
        Services.AddScoped<IQuienLeeTenantTec>(_ => doble);
        var cut = Render<QuienLeeMisDocumentos>();
        var otraFila = $"tr[data-cliente='{ClienteRevocadoId}'] .req-accion button";

        cut.Find($"tr[data-cliente='{OtroClienteEmpresarialId}'] .req-accion button").Click();
        var envio = cut.Find("[role=dialog] .boton-destructivo").ClickAsync(new MouseEventArgs());
        try
        {
            cut.WaitForAssertion(() => doble.Revocados.Should().Equal(OtroClienteEmpresarialId));
            // La X no cierra durante el envío (salvo que tarde); si el cierre llega, la página debe responder igual.
            await cut.InvokeAsync(() => cut.FindComponents<Modal>().Single(m => m.Instance.Visible).Instance.VisibleChanged.InvokeAsync(false));
            cut.FindAll("[role=dialog]").Should().BeEmpty();
            cut.Find(otraFila).Click();
            cut.FindAll("[role=dialog]").Should().BeEmpty();
            cut.Find(".ql-autorizacion button").Click();
            cut.FindAll("[role=dialog]").Should().BeEmpty();
        }
        finally
        {
            pendiente.SetResult(new RespuestaAccionTec(ResultadoAccionTec.Error, "Error de la primera fila"));
            await envio;
        }

        cut.Find("[role=alert]").TextContent.Should().Contain("Error de la primera fila");
        cut.Find(otraFila).Click();
        cut.Find("[role=dialog]").TextContent.Should().Contain("Frío Industrial Cierzo S.L.");
        cut.FindAll("[role=alert]").Should().BeEmpty();
    }

    [Fact]
    public void QuienLee_un_fallo_de_negocio_al_revocar_muestra_su_motivo_y_recarga_el_panorama()
    {
        var doble = new QuienLeeDoble(Panorama())
        {
            RespuestaRevocar = Task.FromResult(new RespuestaAccionTec(ResultadoAccionTec.Error, "Ya habías revocado la lectura a este Cliente.")),
        };
        Services.AddScoped<IQuienLeeTenantTec>(_ => doble);
        var cut = Render<QuienLeeMisDocumentos>();
        var cargasAntes = doble.VecesObtenido;

        cut.FindAll("tbody tr").Single(f => f.TextContent.Contains("Logística Delta Sur S.A.")).QuerySelectorAll("button")
            .Single(b => b.TextContent.Trim() == "Revocar").Click();
        cut.Find("[role=dialog] .boton-destructivo, [role=alertdialog] .boton-destructivo").Click();

        cut.Markup.Should().Contain("Ya habías revocado la lectura a este Cliente.");
        cut.Markup.Should().NotContain("Inténtalo de nuevo");
        doble.VecesObtenido.Should().BeGreaterThan(cargasAntes, "el panorama puede haber cambiado por debajo");
    }

    [Fact]
    public void QuienLee_sin_registro_disponible_avisa_y_no_afirma_que_no_hubo_lecturas()
    {
        Services.AddScoped<IQuienLeeTenantTec>(_ => new QuienLeeDoble(Panorama()) { RegistroDisponible = false });
        var cut = Render<QuienLeeMisDocumentos>();

        cut.FindAll("button.req-nombre").First(b => b.TextContent == "Logística Delta Sur S.A.").Click();

        var registro = cut.Find("[role=dialog]").TextContent;
        registro.Should().Contain("El registro de lecturas todavía no está disponible");
        registro.Should().NotContain("Ninguna apertura coincide");
        registro.Should().NotContain("0 lecturas");
        registro.Should().NotContain("Alta en la Seguridad Social", "sin registro disponible no se pide");
    }

    [Fact]
    public void AddInboundTenantTec_registra_requerimientos_subida_quien_lee_y_el_aviso_con_backend()
    {
        var servicios = InboundTenantTecServiceCollectionExtensions.AddInboundTenantTec(new ServiceCollection());
        // Requerimientos (demo P1), la subida (P2), quién lee y el aviso de contrato nuevo (B-09b) ya usan datos reales; sus
        // adaptadores necesitan el mediador y el almacenamiento, que aquí no se registran.
        servicios.Should().ContainSingle(d => d.ServiceType == typeof(IRequerimientosTenantTec))
            .Which.ImplementationType.Should().Be(typeof(RequerimientosTenantTecConBackend));
        servicios.Should().ContainSingle(d => d.ServiceType == typeof(ISubidaDocumentoTenantTec))
            .Which.ImplementationType.Should().Be(typeof(SubidaDocumentoTenantTecConBackend));
        servicios.Should().ContainSingle(d => d.ServiceType == typeof(IQuienLeeTenantTec))
            .Which.ImplementationType.Should().Be(typeof(QuienLeeTenantTecConBackend));
        servicios.Should().ContainSingle(d => d.ServiceType == typeof(IAvisoContratoTenantTec))
            .Which.ImplementationType.Should().Be(typeof(AvisoContratoTenantTecConBackend));
    }

    [Fact]
    public void QuienLee_sin_nombre_de_quien_concedio_muestra_solo_la_fecha_y_no_deja_la_frase_a_medias()
    {
        // B-09b: el nombre sale del directorio de usuarios alcanzables desde el Tenant activo; si no se resuelve, no se inventa.
        Services.AddScoped<IQuienLeeTenantTec>(_ => new QuienLeeDoble(
            new PanoramaLecturaTec(new AutorizacionUnicaTec(true, new DateOnly(2026, 11, 10), null), [], TieneCuentaPropiaAdministradora: true)));

        var cut = Render<QuienLeeMisDocumentos>();

        cut.Markup.Should().Contain("El 10/11/2026");
        cut.Markup.Should().NotContain("El 10/11/2026, por");
    }

    [Fact]
    public void QuienLee_sin_backend_avisa_de_que_todavia_no_se_puede_consultar_y_no_inventa_una_autorizacion()
    {
        UsarSinBackend();

        var cut = Render<QuienLeeMisDocumentos>();

        cut.Markup.Should().Contain("Todavía no se puede consultar quién lee tus documentos");
        cut.Markup.Should().NotContain("Concedida");
        cut.FindAll("table").Should().BeEmpty();
    }

    [Fact]
    public void QuienLee_muestra_la_autorizacion_unica_concedida_y_a_cada_Cliente_empresarial_con_su_estado_y_su_accion()
    {
        Services.AddScoped<IQuienLeeTenantTec>(_ => new QuienLeeDoble(Panorama()));

        var cut = Render<QuienLeeMisDocumentos>();

        cut.Find("h1").TextContent.Should().Contain("Quién lee mis documentos");
        cut.FindAll(".cabecera-pagina-kicker").Should().BeEmpty("el grupo del menú ya está en las migas: Outbound tampoco pone antetítulo");
        cut.Markup.Should().Contain("Autorización única de reutilización");
        cut.Markup.Should().Contain("Concedida");
        cut.Markup.Should().Contain("El 10/11/2026, por Javier Lacasa");
        cut.Markup.Should().Contain("Pendiente de validar");
        var filas = cut.FindAll("tbody tr");
        filas.Should().HaveCount(2);
        var lee = filas.Single(f => f.TextContent.Contains("Logística Delta Sur S.A."));
        lee.TextContent.Should().Contain("2 contratos de acceso activos");
        lee.TextContent.Should().Contain("Documentos de la Empresa, de 24 Trabajadores y de 6 vehículos");
        lee.TextContent.Should().Contain("Puede leer");
        lee.QuerySelectorAll(".badge-exito").Should().ContainSingle();
        lee.QuerySelectorAll("button").Should().Contain(b => b.TextContent.Trim() == "Revocar");
        var revocado = filas.Single(f => f.TextContent.Contains("Frío Industrial Cierzo S.L."));
        revocado.TextContent.Should().Contain("Revocado el 01/10/2026");
        revocado.TextContent.Should().Contain("1 contrato de acceso activo").And.NotContain("1 contratos");
        revocado.TextContent.Should().Contain("Leía: Documentos de la Empresa, de 3 Trabajadores y de 1 vehículos");
        revocado.QuerySelectorAll("button").Should().Contain(b => b.TextContent.Trim() == "Autorizar");
    }

    [Fact]
    public void QuienLee_revocar_pide_confirmacion_con_sus_consecuencias_y_revoca_al_Cliente_empresarial_correcto()
    {
        var doble = new QuienLeeDoble(Panorama());
        Services.AddScoped<IQuienLeeTenantTec>(_ => doble);
        var cut = Render<QuienLeeMisDocumentos>();

        cut.FindAll("tbody tr").Single(f => f.TextContent.Contains("Logística Delta Sur S.A.")).QuerySelectorAll("button")
            .Single(b => b.TextContent.Trim() == "Revocar").Click();

        var dialogo = cut.Find("[role=dialog], [role=alertdialog]").TextContent;
        dialogo.Should().Contain("Revocar la lectura de Logística Delta Sur S.A.");
        dialogo.Should().Contain("Lo que ya validó se conserva como prueba.");
        dialogo.Should().Contain("Puedes volver a autorizarlo cuando quieras.");
        doble.Revocados.Should().BeEmpty();

        cut.Find("[role=dialog] .boton-destructivo, [role=alertdialog] .boton-destructivo").Click();

        doble.Revocados.Should().Equal(OtroClienteEmpresarialId);
    }

    [Fact]
    public void QuienLee_autorizar_restablece_exactamente_la_revocacion_que_muestra_la_fila()
    {
        // E03: «Autorizar» envía la revocación vista, no «la vigente»; si ya no lo es, el Command no cierra otra posterior.
        var doble = new QuienLeeDoble(Panorama());
        Services.AddScoped<IQuienLeeTenantTec>(_ => doble);
        var cut = Render<QuienLeeMisDocumentos>();

        cut.FindAll("tbody tr").Single(f => f.TextContent.Contains("Frío Industrial Cierzo S.L.")).QuerySelectorAll("button")
            .Single(b => b.TextContent.Trim() == "Autorizar").Click();

        doble.Restablecidos.Should().BeEmpty();
        cut.Find("[role=dialog], [role=alertdialog]").TextContent.Should().Contain("Frío Industrial Cierzo S.L.");
        cut.Find("[role=dialog] .boton-primario, [role=alertdialog] .boton-primario").Click();
        doble.Restablecidos.Should().Equal((ClienteRevocadoId, RevocacionMostradaId));
    }

    [Fact]
    public void QuienLee_envia_solo_la_Empresa_elegida_y_muestra_la_guardada()
    {
        var primera = EmpresaPropia with { EmpresaId = Guid.NewGuid(), RequiereEleccion = true };
        var segunda = new EmpresaAutorizanteTec("Segunda", "B10380194", Guid.NewGuid()) { RequiereEleccion = true };
        var doble = new QuienLeeDoble(Panorama(false) with { Autorizante = null, OpcionesAutorizantes = [primera, segunda] })
        {
            TrasConceder = Panorama() with
            {
                Autorizacion = Panorama().Autorizacion with { ConsentimientoId = Guid.NewGuid() },
                EmpresaAutorizada = segunda,
            },
        };
        Services.AddScoped<IQuienLeeTenantTec>(_ => doble);
        var cut = Render<QuienLeeMisDocumentos>();
        cut.Find(".ql-autorizacion button").Click();
        cut.FindAll(".au-casilla").Should().BeEmpty();
        cut.Find(".au-cuerpo select").Change(segunda.EmpresaId.ToString());
        cut.Find(".au-casilla input").Change(true);
        BotonDelDialogo(cut, "Dar permiso").Click();
        doble.Autorizantes.Should().Equal(segunda);
        cut.Find(".ql-autorizacion").TextContent.Should().Contain("Segunda · B10380194");
    }

    [Fact]
    public void QuienLee_apagada_avisa_sin_ofrecer_la_accion()
    {
        // Mutante: ofrecer el botón solo por tener cuenta propia.
        var doble = new QuienLeeDoble(Panorama(false) with { Autorizante = null });
        Services.AddScoped<IQuienLeeTenantTec>(_ => doble);
        var cut = Render<QuienLeeMisDocumentos>();

        cut.Find(".ql-autorizacion").TextContent.Should().Contain("La autorización única todavía no está disponible.");
        cut.Find(".ql-autorizacion").TextContent.Should().NotContain("No podemos identificar ninguna empresa");
        cut.FindAll(".ql-autorizacion button").Should().BeEmpty();
        cut.FindAll(".au-casilla").Should().BeEmpty();
        doble.Versiones.Should().BeEmpty();
    }

    [Fact]
    public void QuienLee_con_datos_incompletos_pide_revisarlos_sin_ofrecer_la_accion()
    {
        // Mutante: confundir la falta de identificación con la publicación cerrada.
        var doble = new QuienLeeDoble(Panorama(false) with { Autorizante = null, DatosEmpresaIncompletos = true });
        Services.AddScoped<IQuienLeeTenantTec>(_ => doble);
        var cut = Render<QuienLeeMisDocumentos>();
        cut.Find(".ql-autorizacion").TextContent.Should().Contain("No podemos identificar ninguna empresa con razón social y CIF.")
            .And.Contain("Revisa los datos de tu empresa antes de autorizar.").And.NotContain("todavía no está disponible");
        cut.FindAll(".ql-autorizacion button").Should().BeEmpty();
    }

    [Fact]
    public void QuienLee_en_catalan_mantiene_el_texto_legal_en_espanol_y_los_lectores_en_catalan()
    {
        // Mutantes: heredar el idioma de la pantalla en el título o el botón, o el del texto legal en los lectores.
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("ca-ES");
            Services.AddScoped<IQuienLeeTenantTec>(_ => new QuienLeeDoble(Panorama(false)));
            var cut = Render<QuienLeeMisDocumentos>();
            cut.Find(".ql-autorizacion button").Click();
            cut.Find("[role=dialog] h2[lang=es]").TextContent.Should().Be(TextoAutorizacionUnica.Vigente.Titulo);
            cut.Find(".au-cuerpo").GetAttribute("lang").Should().Be("es");
            cut.Find(".au-lectores[lang=ca-ES]").TextContent.Should().Contain("Qui llegirà els teus documents");
            BotonDelDialogo(cut, "Dar permiso").QuerySelector("[lang=es]")!.TextContent.Should().Be("Dar permiso");
            BotonDelDialogo(cut, "Cancel·la").Closest("[lang=es]").Should().BeNull();
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task QuienLee_exige_la_casilla_envia_una_vez_la_version_vista_y_relee_la_fecha_guardada()
    {
        // Mutantes: premarcar, omitir información, reenviar durante el guardado o fabricar la fecha en Web.
        var pendiente = new TaskCompletionSource<RespuestaAccionTec>(TaskCreationOptions.RunContinuationsAsynchronously);
        var doble = new QuienLeeDoble(Panorama(false))
        {
            Conceder = () => pendiente.Task,
            TrasConceder = Panorama() with
            {
                Autorizacion = new AutorizacionUnicaTec(true, new DateOnly(2026, 11, 10), null,
                    OtorgadaEnUtc: new DateTime(2026, 11, 10, 8, 0, 0, DateTimeKind.Utc)),
            },
        };
        Services.AddScoped<IQuienLeeTenantTec>(_ => doble);
        var cut = Render<QuienLeeMisDocumentos>();
        cut.Find(".ql-autorizacion button").Click();
        cut.Find(".au-casilla input").HasAttribute("checked").Should().BeFalse();
        BotonDelDialogo(cut, "Dar permiso").HasAttribute("disabled").Should().BeTrue();
        cut.Find(".au-cuerpo p a").Click();
        var texto = TextoAutorizacionUnica.Vigente;
        cut.FindAll("#au-informacion p").Select(p => p.TextContent).Should().Equal(
            texto.Informacion.Select(p => string.Format(p, EmpresaPropia.RazonSocial, EmpresaPropia.Cif)));
        var dialogo = cut.Find("[role=dialog]").TextContent;
        dialogo.Should().Contain("Autorización única").And.Contain("uno a uno").And.Contain("versión AU-TEC 0.2.");
        dialogo.Should().Contain("en nombre de Montajes Moncayo S.L.").And.Contain("CIF B10380186");
        dialogo.Should().Contain("3.13. Cambios de este texto.").And.Contain("privacidad@talveg.es");
        dialogo.Should().NotContainAny("[REVISAR", "[VERIFICAR", "[DECISIÓN", "{{", "consentimiento");
        dialogo.Should().Contain("Logística Delta Sur S.A.").And.NotContain("Frío Industrial Cierzo S.L.");

        cut.Find(".au-casilla input").Change(true);
        BotonDelDialogo(cut, "Dar permiso").HasAttribute("disabled").Should().BeFalse();
        var envio = BotonDelDialogo(cut, "Dar permiso").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => doble.Versiones.Should().ContainSingle());
        // Segundo aviso ya encolado, incluso si el kit ha deshabilitado el botón.
        var segundo = cut.FindComponent<AutorizacionUnicaDialogo>().Instance.OnAutorizar;
        await cut.InvokeAsync(() => segundo.InvokeAsync(EmpresaPropia)).WaitAsync(TimeSpan.FromSeconds(3));
        pendiente.SetResult(ResultadoAccionTec.Hecho);
        await envio;

        doble.Versiones.Should().Equal("AU-TEC 0.2");
        doble.Autorizantes.Should().Equal(EmpresaPropia);
        doble.VecesObtenido.Should().Be(2);
        cut.Find(".ql-autorizacion [role=status]").TextContent.Should().Contain("Autorización guardada el 10/11/2026 · 09:00");
        cut.FindAll(".ql-autorizacion button").Should().BeEmpty();
    }

    [Theory]
    [InlineData("anterior", "El texto ha cambiado. No se ha guardado la autorización. Recarga la página y vuelve a leerlo antes de dar permiso.")]
    [InlineData("carrera", "Tu empresa ya había dado la autorización única.")]
    [InlineData("incierto", "No hemos podido confirmar el resultado.")]
    public void QuienLee_cierra_y_relee_sin_atribuirse_una_concesion_ajena_o_incierta(string caso, string aviso)
    {
        // Mutantes: éxito genérico tras una carrera, fallo rotundo tras perder la respuesta o reutilizar la casilla.
        var doble = new QuienLeeDoble(Panorama(false))
        {
            Conceder = () => caso == "incierto"
                ? throw new OperationCanceledException("texto interno")
                : Task.FromResult(new RespuestaAccionTec(ResultadoAccionTec.Error, aviso)),
            TrasConceder = Panorama(caso != "anterior"),
        };
        Services.AddScoped<IQuienLeeTenantTec>(_ => doble);
        var cut = Render<QuienLeeMisDocumentos>();
        cut.Find(".ql-autorizacion button").Click();
        cut.Find(".au-casilla input").Change(true);
        BotonDelDialogo(cut, "Dar permiso").Click();

        doble.VecesObtenido.Should().Be(2);
        cut.FindAll(".au-casilla").Should().BeEmpty();
        cut.Find("[role=alert]").TextContent.Should().Contain(aviso);
        if (caso == "incierto")
            cut.Find("[role=alert]").TextContent.Should().NotContain("No se ha guardado");
        cut.Find(".contenedor-pagina").TextContent.Should().NotContainAny("Autorización guardada", "No se ha podido conceder", "texto interno");
        if (caso == "anterior")
        {
            cut.Find(".ql-autorizacion button").Click();
            cut.Find(".au-casilla input").HasAttribute("checked").Should().BeFalse();
            BotonDelDialogo(cut, "Dar permiso").HasAttribute("disabled").Should().BeTrue();
        }
    }

    [Theory]
    [InlineData(ResultadoAccionTec.Error, "No se ha guardado la autorización. Recarga la página")]
    [InlineData(ResultadoAccionTec.NoDisponible, "No se ha guardado la autorización. Recarga la página")]
    [InlineData(ResultadoAccionTec.Hecho, "Se ha guardado la autorización. Recarga la página")]
    public void QuienLee_con_respuesta_sin_mensaje_y_sin_fecha_no_anuncia_incertidumbre(ResultadoAccionTec resultado, string aviso)
    {
        // Mutante: usar la falta de mensaje o de fecha como si se hubiera perdido la respuesta.
        var doble = new QuienLeeDoble(Panorama(false))
        {
            Conceder = () => Task.FromResult(new RespuestaAccionTec(resultado)),
            TrasConceder = Panorama(resultado == ResultadoAccionTec.Hecho),
        };
        Services.AddScoped<IQuienLeeTenantTec>(_ => doble);
        var cut = Render<QuienLeeMisDocumentos>();
        cut.Find(".ql-autorizacion button").Click();
        cut.Find(".au-casilla input").Change(true);
        BotonDelDialogo(cut, "Dar permiso").Click();

        doble.VecesObtenido.Should().Be(2);
        cut.Find("[role=alert]").TextContent.Should().Contain(aviso).And.NotContain("No hemos podido confirmar");
        cut.FindAll(".au-casilla").Should().BeEmpty();
    }

    [Fact]
    public async Task QuienLee_distingue_carga_error_y_vacio_al_reintentar()
    {
        var pendiente = new TaskCompletionSource<RegistroLecturaTec?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var doble = new QuienLeeDoble(Panorama())
        {
            ConsultarRegistro = _ => pendiente.Task.IsCompleted
                ? Task.FromResult<RegistroLecturaTec?>(new RegistroLecturaTec(new Dictionary<Guid, OpcionDocumentoTec>(), [], null))
                : pendiente.Task,
        };
        Services.AddScoped<IQuienLeeTenantTec>(_ => doble);
        var cut = Render<QuienLeeMisDocumentos>();
        var carga = cut.Find("button.req-nombre").ClickAsync(new MouseEventArgs());
        try
        {
            cut.WaitForAssertion(() => cut.Find("[role=dialog] [role=status]").TextContent.Should().Contain("Cargando aperturas"));
        }
        finally
        {
            pendiente.SetException(new InvalidOperationException("Fallo de la consulta"));
            await carga;
        }

        cut.Find("[role=dialog] [role=alert]").TextContent.Should().Contain("No se han podido consultar");
        cut.Find("[role=dialog]").TextContent.Should().NotContain("Ninguna apertura");
        BotonDelDialogo(cut, "Reintentar").Click();
        cut.Find("[role=dialog]").TextContent.Should().Contain("Ninguna apertura coincide");
        cut.FindAll("[role=dialog] [role=alert]").Should().BeEmpty();
    }

    private IRenderedComponent<QuienLeeMisDocumentos> AbrirRegistro(QuienLeeDoble doble)
    {
        Services.AddScoped<IQuienLeeTenantTec>(_ => doble);
        var cut = Render<QuienLeeMisDocumentos>();
        cut.Find("button.req-nombre").Click();
        return cut;
    }

    private static RegistroLecturaTec PaginaRegistro(string tipo, CursorAperturas? siguiente = null) =>
        new(new Dictionary<Guid, OpcionDocumentoTec> { [DocumentoRegistroId] = new($"{tipo} · Ana Pérez") },
            [new AperturaTec(DocumentoRegistroId, "12/11/2026 · 09:30", tipo, "Ana Pérez")], siguiente);

    [Fact]
    public async Task QuienLee_conserva_el_campo_de_fecha_durante_la_carga_y_descarta_la_respuesta_anterior()
    {
        var pendiente = new TaskCompletionSource<RegistroLecturaTec?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var doble = new QuienLeeDoble(Panorama())
        {
            ConsultarRegistro = filtro => filtro.Desde?.Year == 2 ? pendiente.Task
                : Task.FromResult<RegistroLecturaTec?>(PaginaRegistro(filtro.Desde is null ? "Inicial" : "Reciente")),
        };
        var cut = AbrirRegistro(doble);
        var campo = typeof(QuienLeeMisDocumentos).GetField("_campoDesde", BindingFlags.Instance | BindingFlags.NonPublic)!;
        // El campo de fecha es un componente del kit: lo que no debe cambiar durante la carga es esa misma instancia (y su input).
        CampoFecha Desde() => (CampoFecha)campo.GetValue(cut.Instance)!;
        var inicial = Desde();
        inicial.Should().NotBeNull();
        const string desde = "[role=dialog] input[data-campo-fecha]";
        var idInicial = cut.FindAll(desde)[0].Id;
        idInicial.Should().NotBeNullOrEmpty();
        var carga = cut.FindAll(desde)[0].InputAsync(new ChangeEventArgs { Value = "10/11/0002" });
        try
        {
            cut.WaitForAssertion(() => cut.Find("[role=dialog] [role=status]").TextContent.Should().Contain("Cargando"));
            Desde().Should().BeSameAs(inicial);
            cut.FindAll(desde)[0].Id.Should().Be(idInicial);
            cut.FindAll("[role=dialog] tbody").Should().BeEmpty();
            BotonDelDialogo(cut, "Siguiente").HasAttribute("disabled").Should().BeTrue();
            await cut.FindAll(desde)[0].InputAsync(new ChangeEventArgs { Value = "10/11/2026" });
            cut.Find("[role=dialog] tbody").TextContent.Should().Contain("Reciente");
            Desde().Should().BeSameAs(inicial);
        }
        finally
        {
            pendiente.SetResult(PaginaRegistro("Antigua"));
            await carga;
        }
        Desde().Should().BeSameAs(inicial);
        cut.FindAll(desde)[0].Id.Should().Be(idInicial);
        cut.Find("[role=dialog] tbody").TextContent.Should().Contain("Reciente").And.NotContain("Antigua");
        cut.Find("[role=dialog] select").TextContent.Should().Contain("Inicial").And.NotContain("Antigua");
    }

    [Fact]
    public void QuienLee_tras_un_error_conserva_los_filtros_y_reintenta_la_misma_consulta()
    {
        var fallar = false;
        var tipo = "Seguro";
        var doble = new QuienLeeDoble(Panorama())
        {
            ConsultarRegistro = _ => fallar ? throw new InvalidOperationException("Fallo de la consulta")
                : Task.FromResult<RegistroLecturaTec?>(PaginaRegistro(tipo)),
        };
        var cut = AbrirRegistro(doble);
        cut.Find("[role=dialog] select").Change(DocumentoRegistroId.ToString());
        fallar = true;
        cut.FindAll("[role=dialog] input[data-campo-fecha]")[0].Input("10/11/2026");
        cut.Find("[role=dialog] [role=alert]").TextContent.Should().Contain("No se han podido consultar");
        cut.Find("[role=dialog] select").TextContent.Should().Contain("Seguro");
        cut.FindAll("[role=dialog] tbody").Should().BeEmpty();
        BotonDelDialogo(cut, "Siguiente").HasAttribute("disabled").Should().BeTrue();
        fallar = false;
        tipo = "Seguro actualizado";
        BotonDelDialogo(cut, "Reintentar").Click();
        cut.Find("[role=dialog] select").TextContent.Should().Contain(tipo);
        doble.Consultas.Should().HaveCount(4);
        doble.Consultas[^2].IncluirOpciones.Should().BeFalse();
        doble.Consultas[^1].Should().Be(doble.Consultas[^2] with { IncluirOpciones = true });
        doble.Consultas[^1].DocumentoId.Should().Be(DocumentoRegistroId);
        doble.Consultas[^1].Desde.Should().Be(new DateOnly(2026, 11, 10));
        cut.Find("[role=dialog] tbody").TextContent.Should().Contain("Seguro");
    }

    [Fact]
    public void QuienLee_un_rango_invertido_avisa_junto_a_hasta_y_no_consulta_hasta_corregirlo()
    {
        var doble = new QuienLeeDoble(Panorama());
        var cut = AbrirRegistro(doble);
        const string fechas = "[role=dialog] input[data-campo-fecha]";
        cut.FindAll(fechas)[0].Input("12/11/2026");
        cut.FindAll(fechas)[1].Input("11/11/2026");
        doble.Consultas.Should().HaveCount(2);
        var hasta = cut.FindAll(fechas)[1];
        hasta.GetAttribute("aria-invalid").Should().Be("true");
        var aviso = cut.Find("[role=dialog] [role=alert]");
        aviso.TextContent.Should().Contain("fecha final");
        hasta.GetAttribute("aria-describedby").Should().Contain(aviso.Id, "el aviso queda ligado al campo «Hasta»");
        cut.FindAll(fechas)[0].GetAttribute("aria-invalid").Should().BeNull("el aviso es de «Hasta», no de «Desde»");
        cut.FindAll("[role=dialog] tbody").Should().BeEmpty();
        cut.FindAll(fechas)[1].Input("12/11/2026");
        doble.Consultas.Should().HaveCount(3);
        cut.FindAll("[role=dialog] [role=alert]").Should().BeEmpty();
        cut.FindAll("[role=dialog] tbody tr").Should().ContainSingle();
    }

    // Los filtros de fecha son el campo del kit (dd/mm/aaaa con calendario), no el control nativo del navegador; el resto de
    // filtros del registro no cambia.
    [Fact]
    public void QuienLee_los_filtros_de_fecha_usan_el_campo_del_kit_y_no_el_del_navegador()
    {
        var cut = AbrirRegistro(new QuienLeeDoble(Panorama()));

        cut.FindAll("[role=dialog] input[type=date]").Should().BeEmpty("el control nativo del navegador ya no se usa");
        cut.FindAll("[role=dialog] input[data-campo-fecha]").Should().HaveCount(2);
        cut.FindAll("[role=dialog] .campo-fecha label").Select(l => l.TextContent.Trim()).Should().Equal("Desde", "Hasta");
        cut.FindAll("[role=dialog] .campo-fecha-boton").Should().HaveCount(2, "cada campo trae su calendario");
        cut.FindAll("[role=dialog] .ql-filtros select").Should().ContainSingle("el filtro por documento sigue donde estaba");
    }

    // Un texto a medias no es una fecha: no se consulta con «sin fecha» (la lista sería la del registro entero) ni se deja a la
    // vista la de antes, y al completarlo se consulta con la fecha entera.
    [Fact]
    public void QuienLee_una_fecha_a_medias_no_consulta_ni_deja_la_lista_anterior_hasta_completarla()
    {
        var doble = new QuienLeeDoble(Panorama());
        var cut = AbrirRegistro(doble);
        const string fechas = "[role=dialog] input[data-campo-fecha]";
        doble.Consultas.Should().ContainSingle();
        cut.FindAll("[role=dialog] tbody tr").Should().ContainSingle();

        cut.FindAll(fechas)[0].Input("12/11");

        doble.Consultas.Should().ContainSingle("con una fecha a medias no se consulta");
        cut.FindAll("[role=dialog] tbody").Should().BeEmpty();
        BotonDelDialogo(cut, "Siguiente").HasAttribute("disabled").Should().BeTrue();

        cut.FindAll(fechas)[0].Input("12/11/2026");

        doble.Consultas.Should().HaveCount(2);
        doble.Consultas[^1].Desde.Should().Be(new DateOnly(2026, 11, 12));
        cut.FindAll("[role=dialog] tbody tr").Should().ContainSingle();

        cut.FindAll(fechas)[1].Input("13/1");
        doble.Consultas.Should().HaveCount(2, "«Hasta» a medias tampoco consulta");
        cut.FindAll("[role=dialog] tbody").Should().BeEmpty();
        cut.FindAll(fechas)[1].Input("");
        doble.Consultas.Should().HaveCount(2, "de vacío a un texto a medias y vuelta a vacío el filtro no cambió: ni consulta nueva ni vuelta a la primera página");
        cut.FindAll("[role=dialog] tbody tr").Should().ContainSingle();

        cut.FindAll(fechas)[1].Input("13/11/2026");
        doble.Consultas.Should().HaveCount(3);
        cut.FindAll(fechas)[1].Input("13/1");
        doble.Consultas.Should().HaveCount(3, "una fecha entera que pasa a medias no consulta");
        cut.FindAll("[role=dialog] tbody").Should().BeEmpty();
        cut.FindAll(fechas)[1].Input("");
        doble.Consultas.Should().HaveCount(4, "vaciar a propósito una fecha que había es «sin fecha» y vuelve a consultar");
        doble.Consultas[^1].Hasta.Should().BeNull();
        cut.FindAll("[role=dialog] tbody tr").Should().ContainSingle();
    }

    [Fact]
    public void QuienLee_limpiar_filtros_vacia_tambien_una_fecha_a_medias_y_vuelve_a_consultar()
    {
        var doble = new QuienLeeDoble(Panorama());
        var cut = AbrirRegistro(doble);
        const string fechas = "[role=dialog] input[data-campo-fecha]";
        cut.FindAll(fechas)[0].Input("12/11");
        doble.Consultas.Should().ContainSingle();

        BotonDelDialogo(cut, "Limpiar filtros").Click();

        doble.Consultas.Should().HaveCount(2);
        doble.Consultas[^1].Desde.Should().BeNull();
        doble.Consultas[^1].Hasta.Should().BeNull();
        (cut.FindAll(fechas)[0].GetAttribute("value") ?? string.Empty).Should().BeEmpty("el texto a medias se quita con el resto");
        cut.FindAll("[role=dialog] tbody tr").Should().ContainSingle();
    }

    [Fact]
    public async Task QuienLee_el_doble_clic_en_siguiente_solo_avanza_una_pagina()
    {
        var cursor = new CursorAperturas(DateTime.UtcNow, Guid.NewGuid());
        var pendiente = new TaskCompletionSource<RegistroLecturaTec?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var doble = new QuienLeeDoble(Panorama())
        {
            ConsultarRegistro = filtro => filtro.DespuesDe is null
                ? Task.FromResult<RegistroLecturaTec?>(PaginaRegistro("Primera", cursor)) : pendiente.Task,
        };
        var cut = AbrirRegistro(doble);
        var primero = BotonDelDialogo(cut, "Siguiente").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => BotonDelDialogo(cut, "Siguiente").HasAttribute("disabled").Should().BeTrue());
        BotonDelDialogo(cut, "Anterior").HasAttribute("disabled").Should().BeTrue();
        var segundo = BotonDelDialogo(cut, "Siguiente").ClickAsync(new MouseEventArgs());
        pendiente.SetResult(PaginaRegistro("Segunda"));
        await Task.WhenAll(primero, segundo);
        doble.Consultas.Should().HaveCount(2);
        doble.Consultas[^1].DespuesDe.Should().Be(cursor);
        cut.Find("[role=dialog]").TextContent.Should().Contain("Página 2");
        cut.Find("[role=dialog] tbody").TextContent.Should().Contain("Segunda");
    }

    [Fact]
    public void QuienLee_un_documento_abierto_despues_de_entrar_se_puede_elegir_en_el_filtro_y_lleva_su_ordinal()
    {
        var (antiguo, nuevo) = (Guid.NewGuid(), Guid.NewGuid());
        var opciones = new Dictionary<Guid, OpcionDocumentoTec> { [antiguo] = new("Seguro · Ana") };
        List<AperturaTec> aperturas = [new(antiguo, "09:30", "Seguro", "Ana")];
        var doble = new QuienLeeDoble(Panorama())
        {
            ConsultarRegistro = filtro => Task.FromResult<RegistroLecturaTec?>(new RegistroLecturaTec(
                filtro.IncluirOpciones ? new Dictionary<Guid, OpcionDocumentoTec>(opciones) : new Dictionary<Guid, OpcionDocumentoTec>(),
                [.. aperturas], null)),
        };
        var cut = AbrirRegistro(doble);

        opciones[antiguo] = new("Seguro · n.º 1 · Ana", 1);
        opciones[nuevo] = new("Seguro · n.º 2 · Ana", 2);
        aperturas.Insert(0, new(nuevo, "11:10", "Seguro", "Ana"));
        BotonDelDialogo(cut, "Limpiar filtros").Click();

        cut.FindAll("[role=dialog] select option").Select(o => o.GetAttribute("value")).Should().Equal("", antiguo.ToString(), nuevo.ToString());
        cut.Find("[role=dialog] tbody").TextContent.Should().Contain("Seguro · n.º 1").And.Contain("Seguro · n.º 2");
        doble.Consultas.Should().HaveCount(3);
        BotonDelDialogo(cut, "Limpiar filtros").Click();
        doble.Consultas.Should().HaveCount(4, "con las opciones al día basta una consulta");
    }

    [Fact]
    public void QuienLee_pagina_por_organizacion_y_reinicia_el_cursor_con_cada_filtro()
    {
        var cursor = new CursorAperturas(DateTime.UtcNow, Guid.NewGuid());
        var documento = Guid.NewGuid();
        var opciones = new Dictionary<Guid, OpcionDocumentoTec> { [documento] = new("Seguro · n.º 2", 2) };
        var doble = new QuienLeeDoble(Panorama())
        {
            ConsultarRegistro = filtro => Task.FromResult<RegistroLecturaTec?>(new RegistroLecturaTec(
                filtro.IncluirOpciones ? opciones : new Dictionary<Guid, OpcionDocumentoTec>(),
                [new AperturaTec(documento, filtro.DespuesDe is null ? "11:10" : "09:30", "Seguro", "Empresa propia")],
                filtro.DespuesDe is null ? cursor : null)),
        };
        Services.AddScoped<IQuienLeeTenantTec>(_ => doble);
        var cut = Render<QuienLeeMisDocumentos>();
        cut.Find($"tr[data-cliente='{OtroClienteEmpresarialId}'] button.req-nombre").Click();
        BotonDelDialogo(cut, "Siguiente").Click();
        doble.Consultas.Last().DespuesDe.Should().Be(cursor);
        cut.Find("[role=dialog] select").TextContent.Should().Contain("Seguro · n.º 2");
        cut.Find("[role=dialog] tbody").TextContent.Should().Contain("09:30").And.NotContain("11:10").And.Contain("Seguro · n.º 2");
        BotonDelDialogo(cut, "Anterior").Click();
        doble.Consultas.Last().DespuesDe.Should().BeNull();
        cut.Find("[role=dialog] select").TextContent.Should().Contain("Seguro · n.º 2");
        BotonDelDialogo(cut, "Siguiente").Click();
        cut.Find("[role=dialog] select").Change(documento.ToString());
        doble.Consultas.Last().Should().Be(new FiltroAperturas(OtroClienteEmpresarialId, documento, IncluirOpciones: false));
        cut.FindAll("[role=dialog] input[data-campo-fecha]")[0].Input("10/11/2026");
        cut.FindAll("[role=dialog] input[data-campo-fecha]")[1].Input("12/11/2026");
        doble.Consultas.Last().Should().Be(new FiltroAperturas(OtroClienteEmpresarialId, documento,
            new DateOnly(2026, 11, 10), new DateOnly(2026, 11, 12), IncluirOpciones: false));
        BotonDelDialogo(cut, "Limpiar filtros").Click();
        doble.Consultas.Last().Should().Be(new FiltroAperturas(OtroClienteEmpresarialId, IncluirOpciones: false));
        doble.Consultas.First().IncluirOpciones.Should().BeTrue();
        doble.Consultas.Skip(1).Should().OnlyContain(c => !c.IncluirOpciones);
        cut.Find("[role=dialog] select").TextContent.Should().Contain("Seguro · n.º 2");
    }

    [Fact]
    public void QuienLee_el_registro_de_lecturas_nombra_al_Cliente_empresarial_y_ninguna_persona_de_su_organizacion()
    {
        Services.AddScoped<IQuienLeeTenantTec>(_ => new QuienLeeDoble(Panorama()));
        var cut = Render<QuienLeeMisDocumentos>();

        cut.FindAll("button.req-nombre").First(b => b.TextContent == "Logística Delta Sur S.A.").Click();

        var registro = cut.Find("[role=dialog]").TextContent;
        registro.Should().Contain("Registro de lecturas");
        registro.Should().Contain("Alta en la Seguridad Social");
        cut.Find("[role=dialog] thead").TextContent.Should().Contain("De quién");
        cut.Find("[role=dialog] tbody td:nth-child(3)").TextContent.Should().Be("Ana Pérez");
        cut.Find("[role=dialog] select").TextContent.Should().Contain("Ana Pérez");
        var fila = cut.Find("[role=dialog] tbody tr").TextContent;
        fila.Should().Contain("Logística Delta Sur S.A.").And.Contain("12/11/2026 · 09:30");
        fila.Should().NotContain("Javier Lacasa");
        registro.Should().Contain("sin identificar a la persona que los abrió");
    }

    // ---- Tarjeta 4 · Aviso de contrato nuevo ---------------------------------------------------------------------------

    private sealed class AvisosDoble(IReadOnlyList<AvisoContratoTec>? pendientes = null, bool falla = false, bool incierta = false) : IAvisoContratoTenantTec
    {
        public bool Disponible => true;

        public List<string> Llamadas { get; } = [];

        public int Lecturas { get; private set; }

        public Task<IReadOnlyList<AvisoContratoTec>> PendientesAsync(CancellationToken ct = default)
        {
            Lecturas++;
            return falla ? throw new InvalidOperationException("lectura caída (simulada)") : Task.FromResult<IReadOnlyList<AvisoContratoTec>>(pendientes ?? []);
        }

        public Task<ResultadoAccionTec> ConfirmarAsync(AvisoContratoTec aviso, CancellationToken ct = default)
        {
            Llamadas.Add($"confirmar:{aviso.ClienteEmpresarialId}");
            return incierta
                ? throw new ConfirmacionDeComandoInciertaException(new TimeoutException())
                : Task.FromResult(ResultadoAccionTec.Hecho);
        }
    }

    private static AvisoContratoTec Aviso() => new(
        OtroClienteEmpresarialId, "Logística Delta Sur S.A.", "LD", new DateOnly(2026, 11, 13), "Logística Delta Sur S.A.", 2, "Recurrente",
        "01/12/2026 – 30/11/2027", "Carpintería metálica, Instalaciones frigoríficas", "Trabajadores, vehículos y maquinaria",
        [
            new CentroAvisoTec("Planta Zaragoza Norte", "Polígono Malpica, Zaragoza", 12, 17, ["Trabajos en caliente", "Trabajos en altura"]),
            new CentroAvisoTec("Almacén Plaza", "Plataforma Logística Plaza, Zaragoza", 12, 16, ["Convivencia con carretillas"]),
        ],
        5, 7, TienePendientes: true);

    private static List<string> BotonesDelAviso(IRenderedComponent<IComponent> cut) =>
        cut.Find("[role=dialog]").QuerySelectorAll("button").Select(b => b.TextContent.Trim()).ToList();

    // El aviso es el único diálogo con esta nota: la lista de Requerimientos tiene sus propios drawers.
    private static IEnumerable<IElement> DialogosDelAviso(IRenderedComponent<IComponent> cut) =>
        cut.FindAll("[role=dialog]").Where(d => d.QuerySelector(".av-nota") is not null);

    [Theory]
    [InlineData("es-ES", true, "Cliente nuevo: sin confirmar", "Confirma al Cliente si trabajas para él.", "Mis contratos de acceso")]
    [InlineData("ca-ES", true, "Client nou: sense confirmar", "Confirma el Client si treballes per a ell.", "Els meus contractes d'accés")]
    [InlineData("es-ES", false, null, "Puedes confirmar al Cliente", "Mis contratos de acceso")]
    [InlineData("ca-ES", false, null, "Pots confirmar el Client", "Els meus contractes d'accés")]
    public void El_Inicio_solo_abre_el_dialogo_con_pendientes_y_en_ambos_casos_enlaza_a_Mis_contratos(
        string idioma, bool tienePendientes, string? estado, string accion, string destino)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(idioma);
            var avisos = new AvisosDoble([Aviso() with { TienePendientes = tienePendientes }]);
            Services.AddScoped<IAvisoContratoTenantTec>(_ => avisos);

            var cut = Render<AvisoContratoNuevoAlInicio>();

            var aviso = cut.Find(tienePendientes ? "[role=dialog]" : "[data-pieza=banda]");
            aviso.TextContent.Should().Contain(accion).And.Contain("Logística Delta Sur S.A.");
            aviso.QuerySelector("a[href='/inbound/mis-contratos-acceso']")!.TextContent.Should().Be(destino);
            if (tienePendientes)
            {
                aviso.QuerySelector(".av-insignia")!.TextContent.Should().Contain(estado!);
                cut.FindAll("[data-pieza=banda]").Should().BeEmpty();
            }
            else
            {
                cut.FindAll("[role=dialog], button").Should().BeEmpty();
            }
            avisos.Llamadas.Should().BeEmpty();
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task AvisoContratoNuevo_ofrece_Mas_tarde_y_Confirmar_sin_Rechazar_y_Confirmar_llama_al_servicio()
    {
        var avisos = new AvisosDoble();
        Services.AddScoped<IAvisoContratoTenantTec>(_ => avisos);
        var confirmados = 0;
        var cut = Render<AvisoContratoNuevo>(p => p
            .Add(x => x.Aviso, Aviso())
            .Add(x => x.Visible, true)
            .Add(x => x.OnConfirmado, EventCallback.Factory.Create(this, () => confirmados++)));

        var texto = cut.Find("[role=dialog]").TextContent;
        texto.Should().Contain("Logística Delta Sur S.A. te ha dado de alta 2 contratos de acceso");
        texto.Should().Contain("Al confirmar, también aceptas todos sus contratos de acceso pendientes. Los siguientes quedarán activos automáticamente.")
            .And.Contain("Si la autorización de lectura está vigente, este Cliente podrá leer los documentos generales de tu Empresa");
        texto.Should().Contain("Planta Zaragoza Norte");
        texto.Should().Contain("Ya tienes 5 de 7 documentos de la Empresa que pide.");
        BotonesDelAviso(cut).Should().Contain(["Más tarde", "Confirmar"]);
        BotonesDelAviso(cut).Should().NotContain("Rechazar", "el rechazo del par no se puede deshacer todavía desde la UI");

        await BotonDelDialogo(cut, "Confirmar").ClickAsync(new MouseEventArgs());

        avisos.Llamadas.Should().Equal($"confirmar:{OtroClienteEmpresarialId}");
        confirmados.Should().Be(1);
    }

    [Fact]
    public async Task AvisoContratoNuevo_con_confirmacion_incierta_remite_a_comprobarlo_y_no_deja_repetir_a_ciegas()
    {
        var avisos = new AvisosDoble(incierta: true);
        Services.AddScoped<IAvisoContratoTenantTec>(_ => avisos);
        var confirmados = 0;
        var cut = Render<AvisoContratoNuevo>(p => p
            .Add(x => x.Aviso, Aviso())
            .Add(x => x.Visible, true)
            .Add(x => x.OnConfirmado, EventCallback.Factory.Create(this, () => confirmados++)));

        await BotonDelDialogo(cut, "Confirmar").ClickAsync(new MouseEventArgs());

        var texto = cut.Find("[role=dialog]").TextContent;
        texto.Should().Contain("No sabemos si tu respuesta se ha registrado. Compruébalo en «Mis contratos de acceso» antes de repetirla.");
        texto.Should().NotContain("Inténtalo de nuevo");
        BotonDelDialogo(cut, "Confirmar").HasAttribute("disabled").Should().BeTrue();
        confirmados.Should().Be(0);

        await BotonDelDialogo(cut, "Confirmar").ClickAsync(new MouseEventArgs());
        avisos.Llamadas.Should().ContainSingle();

        // Lo que no se supo de un Cliente empresarial no bloquea el aviso del siguiente.
        cut.Render(p => p.Add(x => x.Aviso, Aviso() with { ClienteEmpresarialId = Guid.NewGuid() }));
        BotonDelDialogo(cut, "Confirmar").HasAttribute("disabled").Should().BeFalse();
        cut.Find("[role=dialog]").TextContent.Should().NotContain("No sabemos si tu respuesta");
    }

    [Fact]
    public void AvisoContratoNuevo_no_afirma_lo_que_el_par_no_sabe()
    {
        Services.AddScoped<IAvisoContratoTenantTec>(_ => new AvisosDoble());

        var texto = Render<AvisoContratoNuevo>(p => p.Add(x => x.Aviso, Aviso()).Add(x => x.Visible, true)).Find("[role=dialog]").TextContent;

        texto.Should().NotContain("Desde tu última sesión", "el par sin decidir no dice desde cuándo espera");
        texto.Should().NotContain("primera vez", "un par sin decidir no prueba que sea el primer alta de ese Cliente empresarial");
        texto.Should().NotContain("Solo se te pregunta esta vez", "«Más tarde» lo vuelve a preguntar");
    }

    [Fact]
    public void AvisoContratoNuevo_remite_a_los_documentos_que_se_pidan_solo_si_hay_Centros()
    {
        Services.AddScoped<IAvisoContratoTenantTec>(_ => new AvisosDoble());

        Render<AvisoContratoNuevo>(p => p.Add(x => x.Aviso, Aviso()).Add(x => x.Visible, true))
            .Find("[role=dialog]").TextContent.Should().Contain("Comprueba si se piden documentos para estos Centros.").And.NotContain("evaluación de riesgos", "el aviso no sabe qué se pide");
        Render<AvisoContratoNuevo>(p => p.Add(x => x.Aviso, Aviso() with { Centros = [] }).Add(x => x.Visible, true))
            .Find("[role=dialog]").TextContent.Should().NotContain("para estos Centros", "sin Centros, «estos Centros» no señala ninguno");
    }

    [Fact]
    public async Task AvisoContratoNuevo_sin_backend_no_inventa_la_confirmacion_y_avisa_del_error()
    {
        UsarSinBackend();
        var cut = Render<AvisoContratoNuevo>(p => p.Add(x => x.Aviso, Aviso()).Add(x => x.Visible, true));

        await Boton(cut, "Confirmar").ClickAsync(new MouseEventArgs());

        cut.Markup.Should().Contain("No se ha podido registrar tu respuesta.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Requerimientos_ya_no_pinta_el_aviso_de_contrato_nuevo_ni_lee_los_avisos(bool enLaRutaDeSubir)
    {
        // El aviso sale en el Inicio por el punto de extensión (ComponenteDeInicio); aquí no se pinta, para no abrir dos Modales.
        Services.AddScoped<IRequerimientosTenantTec>(_ => new RequerimientosDoble(true, Datos()));
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();
        var avisos = new AvisosDoble([Aviso()]);
        Services.AddScoped<IAvisoContratoTenantTec>(_ => avisos);

        var cut = enLaRutaDeSubir
            ? Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, PendienteId))
            : Render<Requerimientos>();

        (enLaRutaDeSubir ? cut.FindAll("[role=dialog]") : cut.FindAll("tbody tr")).Should().NotBeEmpty("control positivo: la página se pintó");
        DialogosDelAviso(cut).Should().BeEmpty();
        avisos.Lecturas.Should().Be(0);
    }
}
