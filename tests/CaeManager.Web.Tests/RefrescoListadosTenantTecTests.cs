using System.Reflection;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.CredencialesAcceso.Queries.ObtenerCarnesTec;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Inbound.TenantTec.Pages;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Xunit;

namespace CaeManager.Web.Tests;

public sealed class RefrescoListadosTenantTecTests : BunitContext
{
    private readonly RelojManual _reloj = new();
    private readonly Pagina _pagina;
    private readonly Datos _datos = new();
    private readonly ContextWorkspaceService _panel = new();
    private readonly RegistroQueCapturaTodo<Requerimientos> _registro = new();
    private readonly RegistroQueCapturaTodo<Credenciales> _registroCredenciales = new();

    public RefrescoListadosTenantTecTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        _pagina = new Pagina(JSInterop.JSRuntime);
        Services.AddLocalization();
        Services.AddLogging();
        Services.AddSingleton<ILogger<Requerimientos>>(_registro);
        Services.AddSingleton<ILogger<Credenciales>>(_registroCredenciales);
        Services.AddSingleton<TimeProvider>(_reloj);
        Services.AddSingleton<IJSRuntime>(_pagina);
        Services.AddSingleton<ITenantActual>(_datos);
        Services.AddSingleton<IRequerimientosTenantTec>(_datos);
        Services.AddSingleton<ICarnesTenantTec>(_datos);
        Services.AddSingleton<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();
        Services.AddSingleton(_panel);
    }

    // La pantalla abre en «Por gestionar»; las filas de estas pruebas están enteras en «Todos».
    private IRenderedComponent<Requerimientos> PintarTodos()
    {
        var vista = Render<Requerimientos>();
        VerTodos(vista);
        return vista;
    }

    // Sin lista (sin acceso desde la primera carga) no hay pestañas.
    private static void VerTodos(IRenderedComponent<Requerimientos> vista) => vista.FindAll("[role=tab]").ElementAtOrDefault(1)?.Click();

    private static CampoSelectAvanzado FiltroCliente(IRenderedComponent<Requerimientos> vista) =>
        vista.FindComponents<CampoSelectAvanzado>().Select(c => c.Instance).Single(c => c.EtiquetaAccesible == "Cliente");

    private static Task FiltrarClienteAsync(IRenderedComponent<Requerimientos> vista, string cliente) =>
        vista.InvokeAsync(() => FiltroCliente(vista).ValorChanged.InvokeAsync(cliente));

    private IRenderedComponent<IComponent> Montar(bool credenciales) =>
        credenciales ? Render<Credenciales>() : PintarTodos();

    private Task Minuto(IRenderedComponent<IComponent> vista) =>
        vista.InvokeAsync(() => _reloj.Avanzar(TimeSpan.FromMinutes(1)));

    [Theory]
    [InlineData("import")]
    [InlineData("puedeRefrescarListado")]
    public async Task Si_JS_no_responde_vence_el_plazo_sin_leer_y_el_siguiente_minuto_relee(string llamada)
    {
        var vista = PintarTodos();
        _pagina.SinRespuesta = llamada;
        _datos.Nombre = "Actualizado";
        await Minuto(vista);
        _pagina.TokenPendiente.CanBeCanceled.Should().BeTrue();
        _pagina.TokenPendiente.IsCancellationRequested.Should().BeFalse();
        _reloj.TemporizadoresVivos.Should().Be(2, "siguen activos el minuto y el plazo de JS");
        await vista.InvokeAsync(() => _reloj.Avanzar(TimeSpan.FromSeconds(10)));
        _pagina.TokenPendiente.IsCancellationRequested.Should().BeTrue();
        _reloj.TemporizadoresVivos.Should().Be(1);
        _datos.Lecturas.Should().Be(1);
        _registro.Entradas.Should().ContainSingle();

        _pagina.SinRespuesta = null;
        await Minuto(vista);
        _datos.Lecturas.Should().Be(2);
        vista.Find(".req-nombre").TextContent.Should().Be("Actualizado");
    }

    [Theory]
    [InlineData("import")]
    [InlineData("puedeRefrescarListado")]
    public async Task La_desconexion_es_silenciosa_y_al_reconectar_se_reanuda_la_lectura(string llamada)
    {
        var vista = PintarTodos();
        _pagina.Desconexion = llamada;
        await Minuto(vista);
        await Minuto(vista);
        _datos.Lecturas.Should().Be(1);
        _registro.Entradas.Should().BeEmpty();
        _reloj.TemporizadoresVivos.Should().Be(1);

        _pagina.Desconexion = null;
        await Minuto(vista);
        _datos.Lecturas.Should().Be(2);
    }

    [Theory]
    [InlineData("import")]
    [InlineData("puedeRefrescarListado")]
    public async Task Salir_mientras_se_espera_a_JS_cancela_sin_error(string llamada)
    {
        var vista = PintarTodos();
        _pagina.SinRespuesta = llamada;
        await Minuto(vista);
        _pagina.TokenPendiente.IsCancellationRequested.Should().BeFalse();
        await DisposeComponentsAsync();
        _pagina.TokenPendiente.IsCancellationRequested.Should().BeTrue();
        _reloj.TemporizadoresVivos.Should().Be(0);
        _datos.Lecturas.Should().Be(1);
        _registro.Entradas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cada_minuto_solo_repinta_cambios_reales_y_se_recupera_del_fallo(bool credenciales)
    {
        var vista = Montar(credenciales);
        var renders = vista.RenderCount;
        var anterior = vista.Markup;
        await Minuto(vista);
        _datos.Lecturas.Should().Be(2);
        _pagina.Comprobaciones.Should().Be(2);
        vista.RenderCount.Should().Be(renders, "ni las colecciones nuevas ni la hora de consulta ni los QR son novedades");

        _datos.Nombre = "Actualizado";
        _datos.Fallar = true;
        await Minuto(vista);
        _datos.Lecturas.Should().Be(3);
        vista.Markup.Should().Be(anterior);
        vista.RenderCount.Should().Be(renders);
        _datos.Fallar = false;
        await Minuto(vista);
        vista.Find("tbody").TextContent.Should().Contain("Actualizado");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task La_denegacion_retira_los_datos_y_detiene_el_reloj(bool credenciales, bool excluido)
    {
        var vista = Montar(credenciales);
        vista.Find("tbody").TextContent.Should().Contain("Inicial");
        vista.Find("[data-listado-refrescable][tabindex='-1']");
        if (credenciales)
        {
            _datos.Fallo = new UnauthorizedAccessException("Fallo al leer la clave de firma");
            await vista.Find("tbody button").ClickAsync(new MouseEventArgs());
            vista.Find("[role=alert]");
            vista.Find("tbody").TextContent.Should().Contain("Inicial");
        }
        var lectura = _datos.DetenerSiguiente();
        await Minuto(vista);
        if (!credenciales)
            await vista.Find(".req-nombre").ClickAsync(new MouseEventArgs());
        _datos.Fallo = excluido ? new ActoExcluidoDelEncargoException("Lectura") : new AccesoListadoDenegadoException();
        await vista.InvokeAsync(lectura.SetResult);
        vista.Find(".contenedor-pagina").TextContent.Should().NotContain("Inicial").And.Contain("Tu usuario no puede ver esta página");
        vista.Find("[role=status]").TextContent.Should().Contain("Se ha retirado el listado");
        vista.FindAll("tbody, [role=dialog], [role=alert]").Should().BeEmpty();
        if (credenciales)
        {
            // SinAcceso oculta la tabla aunque los carnés sigan en memoria.
            var carnes = typeof(Credenciales).GetField("_carnes", BindingFlags.Instance | BindingFlags.NonPublic)!;
            carnes.GetValue(vista.Instance).Should().BeNull();
        }
        _reloj.TemporizadoresVivos.Should().Be(0);
        await Minuto(vista);
        _datos.Lecturas.Should().Be(credenciales ? 3 : 2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void La_denegacion_inicial_explica_la_falta_de_acceso_sin_anunciar_una_retirada(bool credenciales)
    {
        _datos.Fallo = new AccesoListadoDenegadoException();
        var vista = Montar(credenciales);
        vista.Find(".contenedor-pagina").TextContent.Should().Contain("Tu usuario no puede ver esta página");
        vista.Find("[role=status]").TextContent.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_encargo_excluido_desde_la_primera_carga_no_se_reintenta(bool credenciales)
    {
        _datos.Fallo = new ActoExcluidoDelEncargoException("Lectura");
        var vista = Montar(credenciales);
        await Minuto(vista);
        _datos.Lecturas.Should().Be(1);
        vista.Find(".contenedor-pagina").TextContent.Should().Contain("Tu usuario no puede ver esta página");
        _reloj.TemporizadoresVivos.Should().Be(0);
    }

    [Fact]
    public async Task Si_persiste_el_fallo_inicial_no_se_duplica_el_registro_y_se_recupera_el_listado()
    {
        _datos.Fallar = true;
        var vista = Render<Requerimientos>();
        await Minuto(vista);
        await Minuto(vista);
        _registro.Entradas.Should().ContainSingle().Which.Nivel.Should().Be(LogLevel.Error);
        _datos.Lecturas.Should().Be(2);
        _datos.Fallar = false;
        await Minuto(vista);
        VerTodos(vista);
        vista.Find(".req-nombre").TextContent.Should().Be("Inicial");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_ruta_de_subida_que_no_abre_el_formulario_no_detiene_el_refresco(bool admiteSubida)
    {
        _datos.AdmiteSubida = admiteSubida;
        var vista = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, _datos.Id));
        vista.FindAll("[role=dialog]").Count.Should().Be(admiteSubida ? 1 : 0);
        _datos.Nombre = "Nuevo";
        await Minuto(vista);

        _datos.Lecturas.Should().Be(admiteSubida ? 1 : 2, "solo el formulario abierto espera");
        if (admiteSubida)
            return;
        VerTodos(vista);
        vista.Find(".req-nombre").TextContent.Should().Be("Nuevo");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_refresco_no_abre_solo_el_formulario_que_la_ruta_no_pudo_abrir(bool desaparece)
    {
        _datos.AdmiteSubida = false;
        var vista = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, _datos.Id));
        _datos.AdmiteSubida = true;
        _datos.SinRequerimientos = desaparece;
        await Minuto(vista);

        _datos.Lecturas.Should().Be(2);
        vista.FindAll("[role=dialog]").Should().BeEmpty("nadie ha pedido subir nada");
        if (desaparece)
            return;
        VerTodos(vista);
        await vista.Find(".req-accion button").ClickAsync(new MouseEventArgs());
        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith($"?gestionar={_datos.Id}");
        // bUnit no monta el Router que quita el parámetro de la ruta /subir al pasar a la lista con ?gestionar=.
        vista.Render(p => p.Add(x => x.RequerimientoId, Guid.Empty));
        vista.WaitForAssertion(() => vista.FindAll(".sub-gestion .sub-zona").Should().ContainSingle("pedido a mano sí se abre"));
    }

    [Fact]
    public async Task Volver_por_direccion_al_que_no_se_pudo_abrir_lo_abre_si_ya_admite_subida()
    {
        _datos.AdmiteSubida = false;
        var vista = Render<Requerimientos>(p => p.Add(x => x.RequerimientoId, _datos.Id));
        _datos.AdmiteSubida = true;
        await Minuto(vista);
        vista.FindAll("[role=dialog]").Should().BeEmpty();

        vista.Render(p => p.Add(x => x.RequerimientoId, Guid.NewGuid()));
        vista.Render(p => p.Add(x => x.RequerimientoId, _datos.Id));
        vista.FindAll("[role=dialog]").Should().ContainSingle();
    }

    [Fact]
    public async Task Volver_de_Gestionar_tras_cambiar_de_Tenant_propietario_retira_la_lista_antes_del_refresco()
    {
        var navegacion = Services.GetRequiredService<NavigationManager>();
        navegacion.NavigateTo($"/inbound/requerimientos?gestionar={_datos.Id}");
        _datos.Estado = EstadoRequerimientoTec.PendienteDeSubir;
        var vista = Render<Requerimientos>();
        vista.Find(".req-barra-gestion").TextContent.Should().Contain("Inicial");

        _datos.TenantId = Guid.NewGuid();
        await vista.InvokeAsync(() => navegacion.NavigateTo("/inbound/requerimientos"));

        vista.WaitForAssertion(() => vista.FindAll("[data-listado-refrescable=retirado]").Should().ContainSingle());
        vista.FindAll(".req-barra-gestion, .sub-gestion, tbody, [role=dialog]").Should().BeEmpty();
        vista.Find(".contenedor-pagina").TextContent.Should().NotContain("Inicial");
    }

    [Fact]
    public async Task El_detalle_pedido_mientras_se_lee_la_lista_se_abre_al_terminar()
    {
        var lectura = _datos.DetenerSiguiente();
        var vista = Render<Requerimientos>();
        await vista.InvokeAsync(() => Services.GetRequiredService<NavigationManager>().NavigateTo($"/inbound/requerimientos?detalle={_datos.Id}"));
        vista.FindAll("[role=dialog]").Should().BeEmpty();
        await vista.InvokeAsync(lectura.SetResult);
        vista.Find("[role=dialog]").TextContent.Should().Contain("Inicial");
    }

    [Fact]
    public async Task El_detalle_pedido_en_el_enlace_se_abre_cuando_la_lista_se_recupera_de_un_fallo()
    {
        _datos.Fallar = true;
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/inbound/requerimientos?detalle={_datos.Id}");
        var vista = Render<Requerimientos>();
        vista.FindAll("[role=dialog]").Should().BeEmpty();

        _datos.Fallar = false;
        await Minuto(vista);
        vista.Find("[role=dialog]").TextContent.Should().Contain("Inicial");

        await vista.Find(".drawer-cerrar").ClickAsync(new MouseEventArgs());
        _datos.Nombre = "Nuevo";
        await Minuto(vista);
        _datos.Lecturas.Should().Be(3);
        vista.FindAll("[role=dialog]").Should().BeEmpty("el enlace se atiende una sola vez");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Los_fallos_consecutivos_se_registran_una_vez_y_se_espacian_hasta_recuperarse(bool credenciales)
    {
        var vista = Montar(credenciales);
        int Registros() => credenciales ? _registroCredenciales.Entradas.Count : _registro.Entradas.Count;
        _datos.Fallar = true;
        int[] intentos = [1, 2, 4, 8, 16];
        for (var minuto = 1; minuto <= 23; minuto++)
        {
            await Minuto(vista);
            _datos.Lecturas.Should().Be(1 + intentos.Count(m => m <= minuto), $"minuto {minuto}");
            Registros().Should().Be(1);
        }
        _datos.Fallar = false;
        _datos.Nombre = "Recuperado";
        await Minuto(vista);
        vista.Find("tbody").TextContent.Should().Contain("Recuperado");
        _datos.Fallar = true;
        await Minuto(vista);
        _datos.Lecturas.Should().Be(8);
        Registros().Should().Be(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_excepcion_del_lector_no_es_una_desconexion_del_circuito(bool fecha)
    {
        var vista = PintarTodos();
        _datos.Fallo = fecha ? new ArgumentOutOfRangeException() : new ObjectDisposedException("lector");
        _datos.Nombre = "Recuperado";
        await Minuto(vista);
        vista.Find(".req-nombre").TextContent.Should().Be("Inicial");
        _datos.Fallo = null;
        await Minuto(vista);
        vista.Find(".req-nombre").TextContent.Should().Be("Recuperado");
    }

    [Fact]
    public async Task El_refresco_con_SinEntrega_mantiene_visible_la_lista_y_aplica_los_cambios()
    {
        _datos.Entrega = EstadoEntregaTec.SinEntrega;
        _datos.Estado = EstadoRequerimientoTec.Guardado;
        var vista = PintarTodos();
        _datos.Nombre = "Actualizado";

        await Minuto(vista);

        _datos.RefrescosSolicitados.Should().Equal(false, true);
        vista.Find(".req-nombre").TextContent.Should().Be("Actualizado");
    }

    [Fact]
    public async Task Una_entrega_indeterminada_descarta_el_refresco_entero_y_conserva_el_filtro()
    {
        var vista = PintarTodos();
        await vista.Find("[data-estado=PendienteDeValidar]").ClickAsync(new MouseEventArgs());
        var anterior = vista.Markup;
        _datos.Entrega = EstadoEntregaTec.NoDisponible;
        _datos.Estado = EstadoRequerimientoTec.Guardado;
        _datos.Nombre = "Actualizado";
        await Minuto(vista);
        _datos.Lecturas.Should().Be(2);
        vista.Markup.Should().Be(anterior);
        _datos.RefrescosSolicitados.Should().Equal(false, true);
        _datos.Entrega = EstadoEntregaTec.LecturaVigente;
        _datos.Estado = EstadoRequerimientoTec.PendienteDeValidar;
        await Minuto(vista);
        vista.Find(".req-nombre").TextContent.Should().Be("Actualizado");
    }

    [Theory]
    [InlineData(true, "oculta")]
    [InlineData(false, "oculta")]
    [InlineData(true, "panel")]
    [InlineData(false, "panel")]
    [InlineData(true, "edicion")]
    [InlineData(false, "edicion")]
    [InlineData(false, "detalle")]
    [InlineData(false, "subida")]
    public async Task Descarta_la_respuesta_y_no_vuelve_a_leer_mientras_haya_impedimento(bool credenciales, string motivo)
    {
        var cambios = false;
        if (motivo == "edicion")
            Render<AvisoCambiosSinGuardar>(p => p.Add(x => x.HayCambios, () => cambios));
        var vista = Montar(credenciales);
        var lectura = _datos.DetenerSiguiente();
        _datos.Nombre = "Descartado";
        await Minuto(vista);
        _datos.Lecturas.Should().Be(2);

        switch (motivo)
        {
            case "oculta": _pagina.Visible = false; break;
            case "panel": await _panel.AbrirAsync(EntidadWorkspace.Empresa, Guid.NewGuid(), "Empresa", "informacion"); break;
            case "edicion": cambios = true; break;
            case "detalle": await vista.Find(".req-nombre").ClickAsync(new MouseEventArgs()); break;
            case "subida":
                ((IRenderedComponent<Requerimientos>)vista).Render(p => p.Add(x => x.RequerimientoId, _datos.Id));
                break;
        }

        if (motivo is "detalle" or "subida") vista.Find("[role=dialog]");
        var renders = vista.RenderCount;
        await vista.InvokeAsync(lectura.SetResult);
        await Minuto(vista);
        _datos.Lecturas.Should().Be(2);
        vista.RenderCount.Should().Be(renders);
        vista.Find("tbody").TextContent.Should().Contain("Inicial").And.NotContain("Descartado");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task No_solapa_ni_la_carga_inicial_ni_la_periodica_y_al_salir_cancela_y_libera(bool credenciales)
    {
        var inicial = _datos.DetenerSiguiente();
        var vista = Montar(credenciales);
        await Minuto(vista);
        _datos.Lecturas.Should().Be(1);
        await vista.InvokeAsync(inicial.SetResult);
        var pendiente = _datos.DetenerSiguiente();
        await Minuto(vista);
        await Minuto(vista);
        _datos.Lecturas.Should().Be(2);
        var token = _datos.Token;
        token.IsCancellationRequested.Should().BeFalse();
        _reloj.TemporizadoresVivos.Should().Be(1);
        _pagina.Liberada.Should().BeFalse();
        await DisposeComponentsAsync();
        token.IsCancellationRequested.Should().BeTrue();
        _reloj.TemporizadoresVivos.Should().Be(0);
        _pagina.Liberada.Should().BeTrue();
        await Renderer.Dispatcher.InvokeAsync(pendiente.SetResult);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Si_cambia_el_tenant_propietario_durante_la_lectura_retira_las_filas_y_detiene_el_reloj(bool credenciales, bool falla)
    {
        var vista = Montar(credenciales);
        var lectura = _datos.DetenerSiguiente();
        _datos.Nombre = "Descartado";
        await Minuto(vista);
        vista.Find("tbody").TextContent.Should().Contain("Inicial");
        _datos.TenantId = Guid.NewGuid();
        _datos.Fallar = falla;
        await vista.InvokeAsync(lectura.SetResult);
        vista.FindAll("tbody").Should().BeEmpty();
        vista.Find("[role=status]").TextContent.Should().Contain("Se ha retirado el listado");
        _reloj.TemporizadoresVivos.Should().Be(0);
        await Minuto(vista);
        _datos.Lecturas.Should().Be(2);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    public async Task Si_cambia_el_tenant_propietario_mientras_responde_el_navegador_retira_el_listado(bool credenciales, int comprobacion)
    {
        var vista = Montar(credenciales);
        _datos.Nombre = "Descartado";
        _pagina.AlComprobar = numero =>
        {
            if (numero == comprobacion) _datos.TenantId = Guid.NewGuid();
        };
        await Minuto(vista);
        _pagina.Comprobaciones.Should().Be(comprobacion);
        _datos.Lecturas.Should().Be(comprobacion);
        vista.FindAll("tbody").Should().BeEmpty();
        _reloj.TemporizadoresVivos.Should().Be(0);
    }

    [Fact]
    public async Task Conserva_el_cliente_empresarial_el_buscador_y_el_estado_al_recibir_un_rechazo()
    {
        _datos.DosEmpresas = true;
        var vista = PintarTodos();
        await FiltrarClienteAsync(vista, "Segunda");
        var buscador = vista.FindComponent<CampoTexto>().Instance;
        await vista.InvokeAsync(() => buscador.ValorChanged.InvokeAsync("Inicial"));
        await vista.Find("[data-estado=Rechazado]").ClickAsync(new MouseEventArgs());
        vista.FindAll("tbody tr").Should().BeEmpty();

        _datos.Estado = EstadoRequerimientoTec.Rechazado;
        await Minuto(vista);
        FiltroCliente(vista).Valor.Should().Be("Segunda");
        vista.Find("[data-estado=Rechazado]").GetAttribute("aria-pressed").Should().Be("true");
        vista.FindComponent<CampoTexto>().Instance.Should().BeSameAs(buscador);
        buscador.Valor.Should().Be("Inicial");
        vista.FindAll("tbody tr").Should().ContainSingle();
        vista.Find(".req-nombre").TextContent.Should().Be("Inicial");
    }

    [Fact]
    public async Task El_detalle_conserva_la_version_abierta_y_al_cerrarlo_se_refresca_solo_el_historial()
    {
        _datos.DosEmpresas = true;
        var anterior = new VersionDocumentoTec(Guid.NewGuid(), DateTimeOffset.UnixEpoch,
            EstadoRequerimientoTec.Rechazado, null, false, "Falta la firma", null);
        _datos.Historial = [anterior];
        var vista = PintarTodos();
        await FiltrarClienteAsync(vista, "Segunda");
        var buscador = vista.FindComponent<CampoTexto>().Instance;
        await vista.InvokeAsync(() => buscador.ValorChanged.InvokeAsync("Otro"));
        var fila = vista.Find("tbody tr").GetAttribute("data-requerimiento");
        fila.Should().NotBeNullOrEmpty();
        var lectura = _datos.DetenerSiguiente();
        _datos.Historial = [anterior with { Id = Guid.NewGuid(), Motivo = "Documento ilegible" }];
        await Minuto(vista);
        await vista.Find(".req-nombre").ClickAsync(new MouseEventArgs());
        await vista.InvokeAsync(lectura.SetResult);
        await Minuto(vista);

        _datos.Lecturas.Should().Be(2);
        vista.Find(".det-historial li").TextContent.Should().Contain("Falta la firma").And.NotContain("Documento ilegible");
        await vista.Find(".drawer-cerrar").ClickAsync(new MouseEventArgs());
        await Minuto(vista);

        FiltroCliente(vista).Valor.Should().Be("Segunda");
        vista.FindComponent<CampoTexto>().Instance.Valor.Should().Be("Otro");
        vista.FindAll("tbody tr").Should().ContainSingle().Which.GetAttribute("data-requerimiento").Should().Be(fila);
        await vista.Find(".req-nombre").ClickAsync(new MouseEventArgs());
        vista.Find(".det-historial li").TextContent.Should().Contain("Documento ilegible").And.NotContain("Falta la firma");
    }

    [Fact]
    public async Task Invertir_las_filas_al_refrescar_conserva_las_vistas_y_la_seleccionada()
    {
        _datos.DosEmpresas = true;
        _datos.InvertirOrden = true;
        _datos.Nombre = "Zeta";
        var vista = PintarTodos();
        var botones = vista.FindAll("[role=tab]").Select(t => t.Id).ToArray();
        vista.Find("[role=tab][aria-selected=true]").TextContent.Should().Contain("Todos");

        _datos.InvertirOrden = false;
        _datos.Nombre = "Actualizado";
        await Minuto(vista);

        vista.Find(".req-nombre").TextContent.Should().Be("Actualizado");
        vista.FindAll("[role=tab]").Select(t => t.Id).Should().Equal(botones);
        vista.Find("[role=tab][aria-selected=true]").TextContent.Should().Contain("Todos");
    }

    [Fact]
    public async Task Invertir_filas_con_el_mismo_nombre_y_sujeto_no_repinta_y_desempata_por_id()
    {
        _datos.Empate = true;
        var vista = PintarTodos();
        var renders = vista.RenderCount;
        _datos.InvertirOrden = true;
        await Minuto(vista);
        _datos.Lecturas.Should().Be(2);
        vista.RenderCount.Should().Be(renders);
        vista.FindAll("tbody tr").Select(f => f.GetAttribute("data-requerimiento"))
            .Should().Equal(_datos.IdMenor.ToString(), _datos.Id.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Conserva_el_filtro_de_empresa_o_centro_aunque_ya_no_haya_coincidencias(bool cambiaEmpresa)
    {
        _datos.DosEmpresas = true;
        var vista = PintarTodos();
        await FiltrarClienteAsync(vista, "Segunda");
        var buscador = vista.FindComponent<CampoTexto>().Instance;
        await vista.InvokeAsync(() => buscador.ValorChanged.InvokeAsync("Otro"));
        string[] valores = ["Empresa", nameof(EntidadRequerimientoTec.Empresa), "Nave", nameof(VigenciaRequerimientoTec.Vigente)];
        foreach (var (filtro, valor) in vista.FindComponents<PastillaFiltro>().Zip(valores))
            await vista.InvokeAsync(() => filtro.Instance.ValorChanged.InvokeAsync(valor));
        await vista.Find("[data-estado=PendienteDeValidar]").ClickAsync(new MouseEventArgs());

        vista.FindComponents<PastillaFiltro>().Select(f => f.Instance.Valor).Should().Equal(valores);

        if (cambiaEmpresa) _datos.Empresa = "Otra empresa";
        else _datos.Centro = "Patio";
        await Minuto(vista);

        vista.FindComponents<PastillaFiltro>().Select(f => f.Instance.Valor).Should().Equal(valores);
        var indice = cambiaEmpresa ? 0 : 2;
        var filtroSinFilas = vista.FindComponents<PastillaFiltro>()[indice].Instance;
        filtroSinFilas.Opciones.Should().Contain(o => o.Valor == valores[indice]);
        FiltroCliente(vista).Valor.Should().Be("Segunda");
        vista.Find("[data-estado=PendienteDeValidar]").GetAttribute("aria-pressed").Should().Be("true");
        vista.FindComponent<CampoTexto>().Instance.Valor.Should().Be("Otro");
        vista.FindAll("tbody").Should().BeEmpty();
        vista.Find(".contenedor-pagina").TextContent.Should().Contain("Ningún requerimiento coincide");
        await vista.InvokeAsync(() => filtroSinFilas.ValorChanged.InvokeAsync(string.Empty));
        vista.Find(".req-nombre").TextContent.Should().Be("Otro");
    }

    [Fact]
    public async Task Al_desaparecer_todos_los_requerimientos_muestra_el_listado_vacio_y_conserva_la_busqueda()
    {
        var vista = PintarTodos();
        var buscador = vista.FindComponent<CampoTexto>().Instance;
        await vista.InvokeAsync(() => buscador.ValorChanged.InvokeAsync("Otro"));

        _datos.SinRequerimientos = true;
        await Minuto(vista);
        vista.Find(".contenedor-pagina").TextContent.Should().Contain("No tienes requerimientos");
        vista.FindAll(".limpiar-filtros-barra").Should().BeEmpty();

        _datos.SinRequerimientos = false;
        await Minuto(vista);
        vista.FindComponent<CampoTexto>().Instance.Valor.Should().Be("Otro");
        vista.Find(".contenedor-pagina").TextContent.Should().Contain("Ningún requerimiento coincide");
    }

    [Fact]
    public async Task Si_desaparece_el_Cliente_empresarial_filtrado_ningun_filtro_se_quita_solo()
    {
        _datos.DosEmpresas = true;
        var vista = PintarTodos();
        await FiltrarClienteAsync(vista, "Segunda");
        var buscador = vista.FindComponent<CampoTexto>().Instance;
        await vista.InvokeAsync(() => buscador.ValorChanged.InvokeAsync("Otro"));
        string[] valores = ["Empresa", nameof(EntidadRequerimientoTec.Empresa), "Nave", nameof(VigenciaRequerimientoTec.Vigente)];
        foreach (var (filtro, valor) in vista.FindComponents<PastillaFiltro>().Zip(valores))
            await vista.InvokeAsync(() => filtro.Instance.ValorChanged.InvokeAsync(valor));
        await vista.Find("[data-estado=PendienteDeValidar]").ClickAsync(new MouseEventArgs());
        vista.Find(".req-nombre").TextContent.Should().Be("Otro");
        vista.FindComponents<PastillaFiltro>().Select(f => f.Instance.Valor).Should().Equal(valores);
        vista.Find("[data-estado=PendienteDeValidar]").GetAttribute("aria-pressed").Should().Be("true");

        _datos.DosEmpresas = false;
        _datos.Tercera = true;
        _datos.InvertirOrden = true;
        await Minuto(vista);
        FiltroCliente(vista).Valor.Should().Be("Segunda");
        FiltroCliente(vista).Opciones.Should().Contain(o => o.Valor == "Segunda");
        vista.FindComponent<CampoTexto>().Instance.Valor.Should().Be("Otro");
        vista.FindComponents<PastillaFiltro>().Select(f => f.Instance.Valor).Should().Equal(valores);
        vista.Find("[data-estado=PendienteDeValidar]").GetAttribute("aria-pressed").Should().Be("true");
        vista.FindAll("tbody").Should().BeEmpty();
        vista.Find(".contenedor-pagina").TextContent.Should().Contain("Ningún requerimiento coincide");
        await vista.Find(".limpiar-filtros-barra").ClickAsync(new MouseEventArgs());
        vista.FindAll(".req-nombre").Select(b => b.TextContent).Should().Equal("Alfa", "Inicial");
    }

    [Fact]
    public async Task La_emision_habilita_la_descarga_y_el_cambio_de_centro_se_ve()
    {
        _datos.Emitido = false;
        var vista = Render<Credenciales>();
        vista.FindAll("tbody button").Should().BeEmpty();
        _datos.Emitido = true;
        await Minuto(vista);
        vista.Find("tbody button");
        _datos.Centro = "Nueva nave";
        await Minuto(vista);
        vista.Find("tbody").TextContent.Should().Contain("Nueva nave");
    }

    [Fact]
    public async Task Un_fallo_al_importar_tras_cambiar_de_Tenant_retira_el_carne_y_no_anuncia_el_nombre_anterior()
    {
        _pagina.ImportacionPdf = new TaskCompletionSource<IJSObjectReference>();
        var vista = Render<Credenciales>();
        var clic = vista.Find("tbody button").ClickAsync(new MouseEventArgs());
        await _pagina.ImportandoPdf.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _datos.TenantId = Guid.NewGuid();
        _pagina.ImportacionPdf.SetException(new JSException("Falló la importación"));
        await clic;

        vista.Find("[data-listado-refrescable=retirado]");
        vista.FindAll("tbody, [role=alert]").Should().BeEmpty();
        vista.Find(".contenedor-pagina").TextContent.Should().NotContain("Inicial");
        _pagina.Descargas.Should().Be(0);
    }

    [Fact]
    public async Task Al_cambiar_los_carnes_el_error_de_descarga_no_conserva_el_nombre_anterior()
    {
        var vista = Render<Credenciales>();
        _datos.Fallar = true;
        await vista.Find("tbody button").ClickAsync(new MouseEventArgs());
        vista.Find("[role=alert]").TextContent.Should().Contain("Inicial");

        _datos.Fallar = false;
        _datos.Nombre = "Actualizado";
        await Minuto(vista);
        vista.Find("tbody").TextContent.Should().Contain("Actualizado");
        vista.Find(".contenedor-pagina").TextContent.Should().NotContain("Inicial");
    }

    [Fact]
    public async Task La_descarga_espera_su_turno_relee_y_bloquea_el_refresco()
    {
        var vista = Render<Credenciales>();
        var refresco = _datos.DetenerSiguiente();
        _datos.Nombre = "Descartado";
        await Minuto(vista);
        var descarga = _datos.DetenerSiguiente();
        _datos.Nombre = "Definitivo";
        _datos.Emitido = false;
        var clic = vista.Find("tbody button").ClickAsync(new MouseEventArgs());
        await vista.InvokeAsync(refresco.SetResult);
        _datos.MaximoSimultaneas.Should().Be(1);
        _datos.Lecturas.Should().Be(3);
        await Minuto(vista);
        _datos.Lecturas.Should().Be(3);
        vista.Find("tbody").TextContent.Should().Contain("Inicial");
        await vista.InvokeAsync(descarga.SetResult);
        await clic;
        vista.Find("tbody").TextContent.Should().Contain("Definitivo");
        _datos.FirmasSolicitadas.Should().Equal(false, false, true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task No_se_entrega_el_PDF_si_cambia_el_Tenant_o_se_cierra_la_pagina_durante_la_importacion(bool cerrar)
    {
        _pagina.ImportacionPdf = new TaskCompletionSource<IJSObjectReference>();
        var vista = Render<Credenciales>();
        var clic = vista.Find("tbody button").ClickAsync(new MouseEventArgs());
        await _pagina.ImportandoPdf.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (cerrar)
            await DisposeComponentsAsync();
        else
            _datos.TenantId = Guid.NewGuid();

        _pagina.ImportacionPdf.SetResult(_pagina);
        await clic;
        _pagina.Descargas.Should().Be(0);
        if (!cerrar)
            vista.FindAll("tbody tr").Should().BeEmpty();
    }

    [Fact]
    public async Task Una_suspension_cambia_el_aviso_aunque_no_cambie_la_lista_de_carnes()
    {
        var contratos = new ContratosParaCarnes();
        Services.AddSingleton<IContratosAccesoTenantTec>(contratos);
        var vista = Render<Credenciales>();
        const string selector = "[data-pieza=carnes-suspension]";
        vista.Find(selector).TextContent.Should().Contain("Contrato suspendido en Nave Oeste");
        contratos.Estado = EstadoContratoTec.Activo;
        await Minuto(vista);
        vista.FindAll(selector).Should().BeEmpty();
        contratos.Estado = EstadoContratoTec.Suspendido;
        await Minuto(vista);
        vista.Find(selector);
        contratos.Visible = false;
        await Minuto(vista);
        vista.FindAll(selector).Should().BeEmpty();
    }

    [Fact]
    public async Task Si_falla_el_aviso_de_suspension_se_conservan_los_carnes_pero_una_denegacion_retira_el_listado()
    {
        var contratos = new ContratosParaCarnes { Fallo = new InvalidOperationException() };
        Services.AddSingleton<IContratosAccesoTenantTec>(contratos);
        var vista = Render<Credenciales>();
        const string selector = "[data-pieza=carnes-suspension]";
        vista.Find("tbody").TextContent.Should().Contain("Inicial");
        vista.FindAll(selector).Should().BeEmpty();

        contratos.Fallo = null;
        await Minuto(vista);
        vista.Find(selector);
        contratos.Fallo = new TimeoutException();
        _datos.Nombre = "Actualizado";
        await Minuto(vista);
        vista.Find("tbody").TextContent.Should().Contain("Actualizado");
        vista.FindAll(selector).Should().BeEmpty();

        contratos.Fallo = new AccesoListadoDenegadoException();
        await Minuto(vista);
        vista.FindAll("tbody").Should().BeEmpty();
        vista.Find("[data-listado-refrescable=retirado]");
    }

    internal sealed class ContratosParaCarnes : IContratosAccesoTenantTec
    {
        public EstadoContratoTec Estado = EstadoContratoTec.Suspendido;
        public bool Visible = true;
        public Exception? Fallo;

        public Task<PanoramaContratosTec?> ObtenerAsync(CancellationToken ct = default) =>
            Fallo is not null ? throw Fallo : Task.FromResult<PanoramaContratosTec?>(Visible
                ? new([new(Guid.NewGuid(), "Primera", ConfirmacionClienteTec.Confirmado,
                    [new(Guid.NewGuid(), "Nave Oeste", Estado, new DateOnly(2026, 1, 1), null)])], true)
                : null);

        public Task<RespuestaDecisionTec> ConfirmarClienteAsync(Guid tenantTceId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<RespuestaDecisionTec> AceptarContratoAsync(Guid contratoAccesoId, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class Datos : IRequerimientosTenantTec, ICarnesTenantTec, ITenantActual
    {
        public Guid Id { get; } = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
        public Guid IdMenor { get; } = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
        private readonly Guid _segunda = Guid.NewGuid();
        private readonly Guid _otra = Guid.NewGuid();
        public Guid? TenantId { get; set; } = Guid.NewGuid();
        public bool Disponible => true;
        public bool DosEmpresas, Tercera, Empate, InvertirOrden, Fallar, SinRequerimientos;
        public bool AdmiteSubida = true;
        public Exception? Fallo;
        public EstadoEntregaTec Entrega = EstadoEntregaTec.LecturaVigente;
        public IReadOnlyList<VersionDocumentoTec> Historial = [];
        public List<bool> FirmasSolicitadas { get; } = [];
        public List<bool> RefrescosSolicitados { get; } = [];
        public bool Emitido = true;
        public string Nombre = "Inicial";
        public string Empresa = "Empresa";
        public string Centro = "Nave";
        public EstadoRequerimientoTec Estado = EstadoRequerimientoTec.PendienteDeValidar;
        public int Lecturas, MaximoSimultaneas;
        public CancellationToken Token;
        private int _simultaneas;
        private TaskCompletionSource? _siguiente;
        public TaskCompletionSource DetenerSiguiente() => _siguiente = new();

        private async Task<IReadOnlyList<T>> LeerAsync<T>(IReadOnlyList<T> filas, CancellationToken ct)
        {
            Token = ct;
            Lecturas++;
            MaximoSimultaneas = Math.Max(MaximoSimultaneas, ++_simultaneas);
            var espera = _siguiente;
            _siguiente = null;
            try
            {
                if (espera is not null) await espera.Task;
                if (Fallo is not null) throw Fallo;
                if (Fallar) throw new TimeoutException();
                return filas;
            }
            finally { _simultaneas--; }
        }

        Task<IReadOnlyList<RequerimientoTec>> IRequerimientosTenantTec.ListarAsync(bool refresco, CancellationToken ct)
        {
            RefrescosSolicitados.Add(refresco);
            if (SinRequerimientos) return LeerAsync<RequerimientoTec>([], ct);
            var fila = new RequerimientoTec(Id, "Primera", Nombre, Empresa, null, EntidadRequerimientoTec.Empresa,
                "Empresa", null, Centro, Estado, VigenciaRequerimientoTec.Vigente, null, 0, null, null, null,
                AccionRequerimientoTec.Subir, true, Historial.Count > 0, false, [], [new("Legal")], Historial, Entrega)
            { AdmiteSubida = AdmiteSubida };
            RequerimientoTec[] filas = DosEmpresas
                ? [fila, fila with { Id = _segunda, ClienteEmpresarial = "Segunda" },
                    fila with { Id = _otra, ClienteEmpresarial = "Segunda", Nombre = "Otro" }]
                : [fila];
            if (Tercera) filas = [fila, fila with { Id = _otra, ClienteEmpresarial = "Tercera", Nombre = "Alfa" }];
            if (Empate) filas = [fila, fila with { Id = IdMenor }];
            if (InvertirOrden) Array.Reverse(filas);
            return LeerAsync(filas, ct);
        }

        Task<IReadOnlyList<CarneTecDto>> ICarnesTenantTec.ListarAsync(bool firmarQr, CancellationToken ct)
        {
            FirmasSolicitadas.Add(firmarQr);
            return LeerAsync<CarneTecDto>([new(Id, Id, "Primera", Id, Nombre, null, "Empresa",
                [new(Centro, null, Emitido ? new DateOnly(2027, 1, 1) : null)], Emitido,
                DateTime.UnixEpoch.AddMinutes(Lecturas), [Lecturas.ToString()])], ct);
        }
    }

    private sealed class Pagina(IJSRuntime resto) : IJSRuntime, IJSObjectReference
    {
        public TaskCompletionSource<IJSObjectReference>? ImportacionPdf;
        public TaskCompletionSource ImportandoPdf { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Descargas;
        public bool Visible = true;
        public string? SinRespuesta, Desconexion;
        public CancellationToken TokenPendiente;
        public Action<int>? AlComprobar;
        public int Comprobaciones;
        public bool Liberada { get; private set; }

        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier == "puedeRefrescarListado" || (identifier == "import" && args is ["./js/visibilidad-pagina.js"]))
            {
                if (identifier == Desconexion) throw new JSDisconnectedException("Desconectado");
                if (identifier == SinRespuesta)
                {
                    TokenPendiente = cancellationToken;
                    return new ValueTask<T>(new TaskCompletionSource<T>().Task);
                }
            }
            return InvokeAsync<T>(identifier, args);
        }

        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args)
        {
            if (identifier == "import" && args is ["./js/descarga-pdf-unido.js"] && ImportacionPdf is not null)
            {
                ImportandoPdf.TrySetResult();
                return new ValueTask<T>((Task<T>)(object)ImportacionPdf.Task);
            }
            if (identifier == "descargarPdf") Descargas++;
            if (identifier == "import" && args is ["./js/visibilidad-pagina.js"])
                return ValueTask.FromResult((T)(object)this);
            if (identifier != "puedeRefrescarListado") return resto.InvokeAsync<T>(identifier, args);
            Comprobaciones++;
            AlComprobar?.Invoke(Comprobaciones);
            return ValueTask.FromResult((T)(object)Visible);
        }

        public ValueTask DisposeAsync() { Liberada = true; return ValueTask.CompletedTask; }
    }
}
