using Bunit;
using CaeManager.Application.Documentos.Queries.ObtenerAcreditacionesDelDocumento;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Documentos;
using CaeManager.Web.Features.Documentos.Components;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Web.Tests;

/// <summary>
/// D-23 y D-24 (lienzo «Documentos · listado sin pestañas», artboards Vista-rapida y Vista-rapida-estados): la pestaña
/// Información de la vista rápida conserva lo que tenía main (datos, «Descargar PDF», «Renovar», «Reclamar») y gana «Ver» después
/// de «Descargar PDF» y la sección «Plataformas CAE». Por rol: el menú «Acreditación ▾» es de quien escribe (Administrador,
/// Gestor CAE); Consulta y el Usuario de Cliente ven la sección con el estado, sin motivo ni menú, aunque el motivo llegara (el
/// servidor ya no se lo manda: ObtenerAcreditacionesDelDocumentoQueryTests; para Consulta, desde la decisión del 2026-11-14).
/// </summary>
public partial class DocumentoWorkspacePanelTests
{
    private static AcreditacionDelDocumentoDto Acreditacion(string plataforma, string clienteEmpresarial, string centro,
        EstadoAcreditacion estado, EstadoVigenciaEnPlataforma vigencia = EstadoVigenciaEnPlataforma.SinConfirmar,
        string? motivo = null, string? url = null) =>
        new(Guid.NewGuid(), Guid.NewGuid(), plataforma, plataforma.ToLowerInvariant(), clienteEmpresarial, centro, estado, vigencia, motivo, url);

    /// <summary>Las dos del artboard Vista-rapida: Nalanda rechazada con motivo y CTAIMA pendiente de subir.</summary>
    private static AcreditacionesDelDocumentoDto DosAcreditaciones() => new(EstadoDocumento.Vencido,
    [
        Acreditacion("Nalanda", "Refrigeración Alcor S.A.", "Centro Norte", EstadoAcreditacion.Rechazada,
            motivo: "Documento ilegible, el escaneo está cortado por el borde", url: "https://nalanda.example/acceso"),
        Acreditacion("CTAIMA", "Aceros Lasarte S.A.", "Nave Berriz", EstadoAcreditacion.PendienteDeSubir),
    ]);

    private IRenderedComponent<DocumentoWorkspacePanel> RenderInformacion(DocumentoDetalleDto detalle, AcreditacionesDelDocumentoDto? acreditaciones,
        bool fallaAcreditaciones = false) =>
        RenderInformacion(new MediatorDocumento { Detalle = detalle, Acreditaciones = acreditaciones, FallaAcreditaciones = fallaAcreditaciones });

    private IRenderedComponent<DocumentoWorkspacePanel> RenderInformacion(MediatorDocumento mediador)
    {
        Services.AddScoped<ToastService>();
        Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        Services.AddScoped<IMediator>(_ => mediador);
        return Render<DocumentoWorkspacePanel>(p => p
            .Add(x => x.EntidadId, mediador.Detalle.Id)
            .Add(x => x.PestanaActiva, "informacion"));
    }

    /// <summary>
    /// El Documento abierto pasa al historial con el panel abierto: «Renovar» → guardar, y la relectura de la cabecera (el doble
    /// devuelve <see cref="MediatorDocumento.DetalleTrasRenovar"/>) ya trae su SustitutoId.
    /// </summary>
    private static async Task PasarAlHistorialAsync(IRenderedComponent<DocumentoWorkspacePanel> cut)
    {
        await cut.FindAll("button").First(b => b.TextContent.Trim() == "Renovar").ClickAsync();
        await cut.FindAll("button").First(b => b.TextContent.Contains("Guardar fechas y comentarios")).ClickAsync();
        cut.WaitForAssertion(() => cut.FindAll(".aviso-historial-documento-360").Should().ContainSingle());
    }

    private static MediatorDocumento MediadorQuePasaAlHistorial()
    {
        var detalle = Detalle();
        return new MediatorDocumento { Detalle = detalle, Acreditaciones = DosAcreditaciones(), DetalleTrasRenovar = detalle with { SustitutoId = Guid.NewGuid() } };
    }

    [Fact]
    public async Task Tras_firmar_en_campo_la_seccion_de_plataformas_vuelve_a_leerse()
    {
        var subida = Acreditacion("Nalanda", "Refrigeración Alcor S.A.", "Centro Norte", EstadoAcreditacion.Subida);
        var mediador = new MediatorDocumento
        {
            Detalle = Detalle() with { ArchivoUrl = "documentos/firmable.pdf" },
            FirmaGuardada = new("firmas/mia.png", DateTime.UtcNow, Guid.NewGuid()),
            Acreditaciones = new(EstadoDocumento.Vigente, [subida]),
            AcreditacionesTrasFirmar = new(EstadoDocumento.Vigente, [subida with { Estado = EstadoAcreditacion.PendienteDeSubir }]),
        };
        // «limpiar» no llega a responder: la firma ya está guardada y la sección se relee sin esperarlo.
        var modulo = JSInterop.SetupModule("./js/firmaEnCampo.js");
        modulo.Mode = JSRuntimeMode.Loose;
        modulo.SetupVoid("limpiar", _ => true);
        var cut = RenderInformacion(mediador);
        cut.WaitForAssertion(() => cut.Markup.Should().Contain(EstadoAcreditacionUi.TextoCapitalizado(EstadoAcreditacion.Subida)));

        cut.Render(p => p.Add(x => x.PestanaActiva, "firma"));
        cut.WaitForAssertion(() => cut.FindAll("button").Should().Contain(b => b.TextContent.Trim() == "Firmar"));
        await cut.FindAll("button").First(b => b.TextContent.Trim() == "Firmar").ClickAsync();
        cut.WaitForAssertion(() => mediador.LecturasAcreditaciones.Should().Be(2));

        cut.Render(p => p.Add(x => x.PestanaActiva, "informacion"));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain(EstadoAcreditacionUi.TextoCapitalizado(EstadoAcreditacion.PendienteDeSubir))
            .And.NotContain(EstadoAcreditacionUi.TextoCapitalizado(EstadoAcreditacion.Subida)));
    }

    // ------------------------------------------------------------- lo que main ya tenía

    [Fact]
    public void Informacion_conserva_los_datos_y_las_acciones_de_main()
    {
        var detalle = Detalle() with { ArchivoUrl = "documentos/certificado.pdf", Comentarios = "Pedido el 28/09" };
        var cut = RenderInformacion(detalle, null);

        cut.FindAll(".celda-info-documento-360 > span:first-child").Select(s => s.TextContent.Trim()).Should().Equal(
            "Propietario", "Tipo de documento", "Fecha de emisión", "Fecha de vencimiento", "Comentarios", "Archivo");
        cut.Find(".acciones-documento-360").TextContent.Should().Contain("Renovar").And.Contain("Reclamar");
        cut.FindAll("[role=tab]").Select(t => t.TextContent.Trim()).Should().Equal("Información", "Validación", "Firma", "Historial");
        cut.Find("a[href='/documentos/" + detalle.Id + "']").Should().NotBeNull("el enlace a Documento 360 sigue en la cabecera");
    }

    // ------------------------------------------------------------- D-24: «Descargar PDF» y «Ver»

    [Fact]
    public async Task Archivo_ofrece_Descargar_PDF_primero_y_Ver_despues_y_Ver_abre_el_visor_del_listado()
    {
        var detalle = Detalle() with { ArchivoUrl = "documentos/certificado.pdf" };
        var cut = RenderInformacion(detalle, null);

        var archivo = cut.Find(".archivo-documento-360");
        archivo.Children.Select(c => c.TextContent.Trim()).Should().Equal(["Descargar PDF", "Ver"], "D-24: «Descargar PDF» primero");
        archivo.Children[0].GetAttribute("href").Should().Be($"/documentos/{detalle.Id}/archivo");
        archivo.Children[0].HasAttribute("download").Should().BeTrue();
        archivo.Children[1].GetAttribute("aria-label").Should().Contain("Certificado TGSS").And.Contain("Refrielectric S.A.");
        cut.FindComponents<VisorDocumento>().Should().BeEmpty("el visor solo se monta mientras está abierto");

        await cut.Find("[data-accion=ver-pdf]").ClickAsync();

        cut.FindComponents<VisorDocumento>().Should().ContainSingle().Which.Instance.DocumentoId.Should().Be(detalle.Id);
    }

    [Fact]
    public async Task Ver_de_un_Documento_vigente_ofrece_Actualizar_documento_como_el_listado()
    {
        var cut = RenderInformacion(Detalle() with { ArchivoUrl = "documentos/certificado.pdf" }, null);

        await cut.Find("[data-accion=ver-pdf]").ClickAsync();

        var visor = cut.FindComponent<VisorDocumento>();
        visor.Instance.PermiteActualizar.Should().BeTrue();
        visor.Markup.Should().Contain("Actualizar documento");
    }

    [Fact]
    public async Task Ver_desde_el_historial_abre_el_visor_sin_Actualizar_documento()
    {
        var cut = RenderInformacion(Detalle() with { ArchivoUrl = "documentos/certificado.pdf", SustitutoId = Guid.NewGuid() }, null);

        await cut.Find("[data-accion=ver-pdf]").ClickAsync();

        var visor = cut.FindComponent<VisorDocumento>();
        visor.Instance.PermiteActualizar.Should().BeFalse("el historial no se gestiona");
        visor.Markup.Should().NotContain("Actualizar documento").And.Contain("Abrir en pestaña nueva");
    }

    [Fact]
    public void Sin_archivo_no_hay_Descargar_PDF_ni_Ver()
    {
        var cut = RenderInformacion(Detalle(), null);

        cut.FindAll(".archivo-documento-360").Should().BeEmpty();
        cut.FindAll("[data-accion=ver-pdf]").Should().BeEmpty();
        cut.Markup.Should().Contain("Sin adjunto");
    }

    // ------------------------------------------------------------- D-23: sección «Plataformas CAE»

    /// <summary>
    /// El motivo del historial de rechazos lo pintan solo los roles de <c>RolesComunicaciones.LecturaReclamaciones</c>
    /// (decisión 2026-11-14): Consulta y el Usuario de Cliente ven la acreditación y su estado, no el motivo, aunque llegara.
    /// </summary>
    [Theory]
    [InlineData(Roles.Administrador, true, true)]
    [InlineData(Roles.DireccionCae, true, true)]
    [InlineData(Roles.CoordinadorCae, true, true)]
    [InlineData(Roles.GestorCae, true, true)]
    [InlineData(Roles.Consulta, false, false)]
    [InlineData(Roles.Cliente, false, false)]
    public void La_seccion_Plataformas_CAE_muestra_cada_acreditacion_y_el_rol_decide_menu_y_motivo(string rol, bool veMenu, bool veMotivo)
    {
        this.ConRolDeEscritura(rol);
        var cut = RenderInformacion(Detalle(), DosAcreditaciones());

        var seccion = cut.Find("[data-seccion=plataformas-cae]");
        seccion.GetAttribute("aria-label").Should().Be("Plataformas CAE");
        seccion.QuerySelector("h3")!.TextContent.Should().Contain("Plataformas CAE").And.Contain("· 2");

        var filas = seccion.QuerySelectorAll("li");
        filas.Should().HaveCount(2, "todos los roles ven las acreditaciones que el servidor les manda");
        filas[0].QuerySelector(".plataforma-acreditacion-documento-360")!.TextContent.Trim().Should().Be("Nalanda");
        filas[0].QuerySelector(".tipo-acreditacion-documento-360")!.TextContent.Trim().Should().Be("Certificado TGSS",
            "sin nombre por plataforma (B2) se pinta el del tipo");
        filas[0].QuerySelector(".contexto-acreditacion-documento-360")!.TextContent.Trim().Should().Be("Refrigeración Alcor S.A. · Centro Norte");
        filas[0].QuerySelector(".estado-acreditacion-documento-360 .badge")!.TextContent.Trim().Should().Be("Rechazada");
        filas[1].QuerySelector(".estado-acreditacion-documento-360 .badge")!.TextContent.Trim().Should().Be("Pendiente de subir");

        var motivos = seccion.QuerySelectorAll(".motivo-acreditacion-documento-360");
        if (veMotivo)
            motivos.Should().ContainSingle().Which.TextContent.Trim().Should().Be("Motivo: Documento ilegible, el escaneo está cortado por el borde");
        else
            motivos.Should().BeEmpty("Consulta y el Usuario de Cliente no ven el motivo aunque llegara");

        seccion.QuerySelectorAll("[data-menu-acreditacion]").Should().HaveCount(veMenu ? 2 : 0,
            "«Acreditación ▾» es de quien escribe; Consulta y el Usuario de Cliente leen");
    }

    [Fact]
    public void El_menu_Acreditacion_va_en_la_cabecera_de_cada_acreditacion_con_las_opciones_de_su_estado()
    {
        var cut = RenderInformacion(Detalle(), DosAcreditaciones());

        var menus = cut.FindAll(".acreditacion-documento-360 > .menu-acreditacion-documento-360 [data-menu-acreditacion]");
        menus.Select(m => m.GetAttribute("data-menu-acreditacion")).Should().Equal(
            nameof(EstadoAcreditacion.Rechazada), nameof(EstadoAcreditacion.PendienteDeSubir));
        cut.FindComponents<MenuAcreditacion>().Select(m => (m.Instance.PlataformaNombre, m.Instance.UrlPortal, m.Instance.PuedeGestionar))
            .Should().Equal(("Nalanda", "https://nalanda.example/acceso", true), ("CTAIMA", (string?)null, true));
    }

    [Fact]
    public void La_acreditacion_con_la_direccion_oculta_se_lo_dice_a_su_menu()
    {
        var oculta = Acreditacion("Nalanda", "Cliente", "Centro", EstadoAcreditacion.Rechazada) with { UrlAccesoOculta = true };
        var sinDireccion = Acreditacion("CTAIMA", "Cliente", "Centro", EstadoAcreditacion.PendienteDeSubir);

        var cut = RenderInformacion(Detalle(), new(EstadoDocumento.Vigente, [oculta, sinDireccion]));

        cut.FindComponents<MenuAcreditacion>().Select(m => (m.Instance.PlataformaNombre, m.Instance.PortalOculto))
            .Should().Equal(("Nalanda", true), ("CTAIMA", false));
    }

    [Theory]
    [InlineData(EstadoAcreditacion.Aceptada, EstadoVigenciaEnPlataforma.NoVenceAqui, "Validada")]
    [InlineData(EstadoAcreditacion.Aceptada, EstadoVigenciaEnPlataforma.SinConfirmar, "Sin vigencia")]
    [InlineData(EstadoAcreditacion.Rechazada, EstadoVigenciaEnPlataforma.SinConfirmar, "Rechazada")]
    [InlineData(EstadoAcreditacion.PendienteDeSubir, EstadoVigenciaEnPlataforma.SinConfirmar, "Pendiente de subir")]
    public void El_estado_de_la_acreditacion_va_en_femenino_como_en_el_listado(EstadoAcreditacion estado, EstadoVigenciaEnPlataforma vigencia, string esperado)
    {
        var cut = RenderInformacion(Detalle(), new(EstadoDocumento.Vigente, [Acreditacion("Dokify", "Cliente", "Centro", estado, vigencia)]));

        cut.Find(".estado-acreditacion-documento-360 .badge").TextContent.Trim().Should().Be(esperado);
    }

    [Fact]
    public void Sin_acreditaciones_en_Plataformas_CAE_no_hay_seccion()
    {
        RenderInformacion(Detalle(), new(EstadoDocumento.Vigente, [])).FindAll("[data-seccion=plataformas-cae]").Should().BeEmpty();
    }

    [Fact]
    public void Un_Documento_en_el_historial_muestra_sus_acreditaciones_sin_menu_ni_dialogos_de_gestion()
    {
        var cut = RenderInformacion(Detalle() with { SustitutoId = Guid.NewGuid() }, DosAcreditaciones());

        cut.Find("[data-seccion=plataformas-cae]").QuerySelectorAll("li").Should().HaveCount(2, "el historial se lee");
        cut.FindAll("[data-menu-acreditacion]").Should().BeEmpty("el historial es inmutable, como «Renovar»");
        cut.FindAll(".menu-acreditacion-documento-360").Should().BeEmpty();
        cut.FindComponents<ModalesAcreditacion>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(Roles.Consulta)]
    [InlineData(Roles.Cliente)]
    public void Quien_solo_lee_no_recibe_el_contenedor_del_menu(string rol)
    {
        this.ConRolDeEscritura(rol);
        var cut = RenderInformacion(Detalle(), DosAcreditaciones());

        cut.FindAll(".menu-acreditacion-documento-360").Should().BeEmpty("sin menú no se reserva su columna");
    }

    [Fact]
    public void Si_la_primera_lectura_de_acreditaciones_falla_el_panel_sigue_mostrando_el_Documento_sin_la_seccion()
    {
        var cut = RenderInformacion(Detalle() with { ArchivoUrl = "documentos/certificado.pdf" }, DosAcreditaciones(), fallaAcreditaciones: true);

        cut.Find(".acciones-documento-360").TextContent.Should().Contain("Renovar");
        cut.FindAll(".archivo-documento-360").Should().ContainSingle();
        cut.FindAll("[data-seccion=plataformas-cae]").Should().BeEmpty();
    }

    [Fact]
    public async Task Si_la_relectura_tras_una_accion_falla_las_filas_siguen_en_pantalla_sin_el_menu()
    {
        var mediador = new MediatorDocumento { Detalle = Detalle(), Acreditaciones = DosAcreditaciones(), FallaAcreditacionesDesdeLectura = 2 };
        var cut = RenderInformacion(mediador);
        cut.FindAll("[data-menu-acreditacion]").Should().HaveCount(2, "la primera lectura fue buena");

        // Lo que hace cualquier diálogo del menú al terminar (marcar, rechazar, validar): AlCambiarAcreditacionAsync relee la sección.
        await cut.InvokeAsync(() => cut.FindComponent<ModalesAcreditacion>().Instance.OnCambio.InvokeAsync());

        mediador.LecturasAcreditaciones.Should().Be(2, "la acción relee la sección y esa relectura falla");
        cut.Find("[data-seccion=plataformas-cae]").QuerySelectorAll("li").Should().HaveCount(2, "se conserva la lista anterior");
        cut.FindAll("[data-menu-acreditacion]").Should().BeEmpty("la lista está desfasada: no se ofrecen acciones sobre un estado viejo");
        cut.FindAll(".menu-acreditacion-documento-360").Should().BeEmpty();
    }

    [Fact]
    public async Task Si_el_Documento_pasa_al_historial_se_retira_el_panel_Gestionar_acreditacion()
    {
        var cut = RenderInformacion(MediadorQuePasaAlHistorial());
        await cut.InvokeAsync(() => cut.FindComponents<MenuAcreditacion>()[0].Instance.OnAccion.InvokeAsync(AccionAcreditacion.Gestionar));
        cut.FindComponents<PanelGestionarAcreditacion>().Should().ContainSingle("«Gestionar acreditación…» abre el panel");

        await PasarAlHistorialAsync(cut);

        cut.FindComponents<PanelGestionarAcreditacion>().Should().BeEmpty("el historial no se gestiona");
    }

    [Fact]
    public async Task Una_opcion_de_un_menu_anterior_al_historial_se_ignora()
    {
        var cut = RenderInformacion(MediadorQuePasaAlHistorial());
        var opcionDelMenuAnterior = cut.FindComponents<MenuAcreditacion>()[0].Instance.OnAccion;

        await PasarAlHistorialAsync(cut);
        cut.FindAll("[data-menu-acreditacion]").Should().BeEmpty();
        await cut.InvokeAsync(() => opcionDelMenuAnterior.InvokeAsync(AccionAcreditacion.SubirVersionCorregida));

        cut.FindComponents<DrawerGestionDocumento>().Should().BeEmpty("el historial no se gestiona aunque llegue la opción");
    }

    [Fact]
    public void El_rol_Cliente_abre_el_panel_con_la_seccion_que_el_servidor_le_manda_sin_motivo_ni_direccion()
    {
        // Lo que el servidor manda al rol Cliente (ObtenerCentroIdsParaGestionAsync vacío): estado sí, motivo y dirección no.
        this.ConRolDeEscritura(Roles.Cliente);
        var cut = RenderInformacion(Detalle(), new(EstadoDocumento.Vencido,
        [
            Acreditacion("Nalanda", "Refrigeración Alcor S.A.", "Centro Norte", EstadoAcreditacion.Rechazada),
            Acreditacion("CTAIMA", "Aceros Lasarte S.A.", "Nave Berriz", EstadoAcreditacion.PendienteDeSubir),
        ]));

        cut.Find(".titulo-documento-360").TextContent.Should().Be("Certificado TGSS");
        cut.Find("[data-seccion=plataformas-cae]").QuerySelectorAll("li").Should().HaveCount(2);
        cut.FindAll(".motivo-acreditacion-documento-360").Should().BeEmpty();
        cut.FindAll("[data-menu-acreditacion]").Should().BeEmpty();
    }

    [Fact]
    public void Si_el_servidor_no_devuelve_nada_no_hay_seccion_ni_dialogos_de_acreditacion()
    {
        var cut = RenderInformacion(Detalle(), null);

        cut.FindAll("[data-seccion=plataformas-cae]").Should().BeEmpty();
        cut.FindComponents<ModalesAcreditacion>().Should().BeEmpty();
    }
}
