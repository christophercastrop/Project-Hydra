using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.CredencialesAcceso.Queries.ObtenerCarnesTec;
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

    public RefrescoListadosTenantTecTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        _pagina = new Pagina(JSInterop.JSRuntime);
        Services.AddLocalization();
        Services.AddLogging();
        Services.AddSingleton<ILogger<Requerimientos>>(_registro);
        Services.AddSingleton<TimeProvider>(_reloj);
        Services.AddSingleton<IJSRuntime>(_pagina);
        Services.AddSingleton<ITenantActual>(_datos);
        Services.AddSingleton<IRequerimientosTenantTec>(_datos);
        Services.AddSingleton<ICarnesTenantTec>(_datos);
        Services.AddSingleton<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();
        Services.AddSingleton(_panel);
    }

    private IRenderedComponent<IComponent> Montar(bool credenciales) =>
        credenciales ? Render<Credenciales>() : Render<Requerimientos>();

    private Task Minuto(IRenderedComponent<IComponent> vista) =>
        vista.InvokeAsync(() => _reloj.Avanzar(TimeSpan.FromMinutes(1)));

    [Theory]
    [InlineData("import")]
    [InlineData("puedeRefrescarListado")]
    public async Task Si_JS_no_responde_vence_el_plazo_sin_leer_y_el_siguiente_minuto_relee(string llamada)
    {
        var vista = Render<Requerimientos>();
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
    public async Task La_desconexion_se_registra_una_vez_y_al_reconectar_se_reanuda_la_lectura(string llamada)
    {
        var vista = Render<Requerimientos>();
        _pagina.Desconexion = llamada;
        await Minuto(vista);
        await Minuto(vista);
        _datos.Lecturas.Should().Be(1);
        _registro.Entradas.Should().ContainSingle();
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
        var vista = Render<Requerimientos>();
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
    [InlineData(true, "oculta")]
    [InlineData(false, "oculta")]
    [InlineData(true, "panel")]
    [InlineData(false, "panel")]
    [InlineData(true, "edicion")]
    [InlineData(false, "edicion")]
    [InlineData(true, "tenant")]
    [InlineData(false, "tenant")]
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
            case "tenant": _datos.TenantId = Guid.NewGuid(); break;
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
    [InlineData(1)]
    [InlineData(2)]
    public async Task Si_cambia_el_tenant_mientras_responde_el_navegador_no_lee_o_no_aplica(int comprobacion)
    {
        var vista = Render<Credenciales>();
        _datos.Nombre = "Descartado";
        _pagina.AlComprobar = numero =>
        {
            if (numero == comprobacion) _datos.TenantId = Guid.NewGuid();
        };
        await Minuto(vista);
        _pagina.Comprobaciones.Should().Be(comprobacion);
        _datos.Lecturas.Should().Be(comprobacion);
        vista.Find("tbody").TextContent.Should().Contain("Inicial");
    }

    [Fact]
    public async Task Conserva_el_cliente_empresarial_el_buscador_y_el_estado_al_recibir_un_rechazo()
    {
        _datos.DosEmpresas = true;
        var vista = Render<Requerimientos>();
        await vista.FindAll("[role=tab]")[1].ClickAsync(new MouseEventArgs());
        var buscador = vista.FindComponent<BuscadorLista>().Instance;
        await vista.InvokeAsync(() => buscador.ValorChanged.InvokeAsync("Inicial"));
        await vista.Find("[data-estado=Rechazado]").ClickAsync(new MouseEventArgs());
        vista.FindAll("tbody tr").Should().BeEmpty();

        _datos.Estado = EstadoRequerimientoTec.Rechazado;
        await Minuto(vista);
        vista.Find("[role=tab][aria-selected=true]").TextContent.Should().Contain("Segunda");
        vista.Find("[data-estado=Rechazado]").GetAttribute("aria-pressed").Should().Be("true");
        vista.FindComponent<BuscadorLista>().Instance.Should().BeSameAs(buscador);
        buscador.Valor.Should().Be("Inicial");
        vista.FindAll("tbody tr").Should().ContainSingle();
        vista.Find(".req-nombre").TextContent.Should().Be("Inicial");
    }

    [Fact]
    public async Task Invertir_las_filas_al_refrescar_conserva_el_orden_de_las_pestanas_y_la_seleccion()
    {
        _datos.DosEmpresas = true;
        _datos.InvertirOrden = true;
        var vista = Render<Requerimientos>();
        var botones = vista.FindAll("[role=tab]").Select(t => t.Id).ToArray();
        vista.Find("[role=tab][aria-selected=true]").TextContent.Should().Contain("Segunda");

        _datos.InvertirOrden = false;
        _datos.Nombre = "Actualizado";
        await Minuto(vista);

        vista.Find(".req-nombre").TextContent.Should().Be("Actualizado");
        vista.FindAll("[role=tab]").Select(t => t.Id).Should().Equal(botones);
        vista.Find("[role=tab][aria-selected=true]").TextContent.Should().Contain("Segunda");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Solo_vuelve_a_todos_el_filtro_de_empresa_o_centro_cuyo_valor_desaparece(bool cambiaEmpresa)
    {
        _datos.DosEmpresas = true;
        var vista = Render<Requerimientos>();
        await vista.FindAll("[role=tab]")[1].ClickAsync(new MouseEventArgs());
        var buscador = vista.FindComponent<BuscadorLista>().Instance;
        await vista.InvokeAsync(() => buscador.ValorChanged.InvokeAsync("Otro"));
        string[] valores = ["Empresa", nameof(EntidadRequerimientoTec.Empresa), "Nave", nameof(VigenciaRequerimientoTec.Vigente)];
        foreach (var (filtro, valor) in vista.FindComponents<PastillaFiltro>().Zip(valores))
            await vista.InvokeAsync(() => filtro.Instance.ValorChanged.InvokeAsync(valor));
        await vista.Find("[data-estado=PendienteDeValidar]").ClickAsync(new MouseEventArgs());

        vista.FindComponents<PastillaFiltro>().Select(f => f.Instance.Valor).Should().Equal(valores);

        if (cambiaEmpresa) _datos.Empresa = "Otra empresa";
        else _datos.Centro = "Patio";
        await Minuto(vista);

        valores[cambiaEmpresa ? 0 : 2] = string.Empty;
        vista.FindComponents<PastillaFiltro>().Select(f => f.Instance.Valor).Should().Equal(valores);
        vista.Find("[role=tab][aria-selected=true]").TextContent.Should().Contain("Segunda");
        vista.Find("[data-estado=PendienteDeValidar]").GetAttribute("aria-pressed").Should().Be("true");
        vista.FindComponent<BuscadorLista>().Instance.Valor.Should().Be("Otro");
        vista.Find(".req-nombre").TextContent.Should().Be("Otro");
    }

    [Fact]
    public async Task Si_desaparece_el_cliente_empresarial_activo_la_primera_pestana_queda_sin_filtros()
    {
        _datos.DosEmpresas = true;
        var vista = Render<Requerimientos>();
        await vista.FindAll("[role=tab]")[1].ClickAsync(new MouseEventArgs());
        var buscador = vista.FindComponent<BuscadorLista>().Instance;
        await vista.InvokeAsync(() => buscador.ValorChanged.InvokeAsync("Otro"));
        string[] valores = ["Empresa", nameof(EntidadRequerimientoTec.Empresa), "Nave", nameof(VigenciaRequerimientoTec.Vigente)];
        foreach (var (filtro, valor) in vista.FindComponents<PastillaFiltro>().Zip(valores))
            await vista.InvokeAsync(() => filtro.Instance.ValorChanged.InvokeAsync(valor));
        await vista.Find("[data-estado=PendienteDeValidar]").ClickAsync(new MouseEventArgs());
        vista.Find(".req-nombre").TextContent.Should().Be("Otro");
        vista.FindComponents<PastillaFiltro>().Select(f => f.Instance.Valor).Should().Equal(valores);
        vista.Find("[data-estado=PendienteDeValidar]").GetAttribute("aria-pressed").Should().Be("true");

        _datos.DosEmpresas = false;
        await Minuto(vista);
        vista.Find("[role=tab][aria-selected=true]").TextContent.Should().Contain("Primera");
        vista.FindComponent<BuscadorLista>().Instance.Valor.Should().BeEmpty();
        vista.FindComponents<PastillaFiltro>().Should().HaveCount(4).And.OnlyContain(f => f.Instance.Valor == string.Empty);
        vista.Find("[data-estado=PendienteDeValidar]").GetAttribute("aria-pressed").Should().Be("false");
        vista.Find(".req-nombre").TextContent.Should().Be("Inicial");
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
    }

    private sealed class Datos : IRequerimientosTenantTec, ICarnesTenantTec, ITenantActual
    {
        public Guid Id { get; } = Guid.NewGuid();
        public Guid? TenantId { get; set; } = Guid.NewGuid();
        public bool Disponible => true;
        public bool DosEmpresas, InvertirOrden, Fallar;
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
                if (Fallar) throw new TimeoutException();
                return filas;
            }
            finally { _simultaneas--; }
        }

        Task<IReadOnlyList<RequerimientoTec>> IRequerimientosTenantTec.ListarAsync(CancellationToken ct)
        {
            var fila = new RequerimientoTec(Id, "Primera", Nombre, Empresa, null, EntidadRequerimientoTec.Empresa,
                "Empresa", null, Centro, Estado, VigenciaRequerimientoTec.Vigente, null, 0, null, null, null,
                AccionRequerimientoTec.Subir, true, false, false, [], [new("Legal")], []);
            RequerimientoTec[] filas = DosEmpresas
                ? [fila, fila with { Id = Guid.NewGuid(), ClienteEmpresarial = "Segunda" },
                    fila with { Id = Guid.NewGuid(), ClienteEmpresarial = "Segunda", Nombre = "Otro" }]
                : [fila];
            if (InvertirOrden) Array.Reverse(filas);
            return LeerAsync(filas, ct);
        }

        Task<IReadOnlyList<CarneTecDto>> ICarnesTenantTec.ListarAsync(CancellationToken ct) =>
            LeerAsync<CarneTecDto>([new(Id, Id, "Primera", Id, Nombre, null, "Empresa",
                [new(Centro, null, Emitido ? new DateOnly(2027, 1, 1) : null)], Emitido,
                DateTime.UnixEpoch.AddMinutes(Lecturas), [Lecturas.ToString()])], ct);
    }

    private sealed class Pagina(IJSRuntime resto) : IJSRuntime, IJSObjectReference
    {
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
