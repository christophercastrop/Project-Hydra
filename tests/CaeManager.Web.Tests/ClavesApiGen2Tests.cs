using Microsoft.Extensions.Logging;
using Bunit;
using CaeManager.Application.ApiKeys.Commands.GenerarClaveApi;
using CaeManager.Application.ApiKeys.Commands.RevocarClaveApi;
using CaeManager.Application.ApiKeys.Queries.ObtenerClavesApi;
using CaeManager.Application.Tenants.Queries.ObtenerDelegaciones;
using CaeManager.Domain.ApiKeys;
using CaeManager.Domain.Common;
using CaeManager.Domain.Tenants;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.ApiKeys.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using System.Globalization;

namespace CaeManager.Web.Tests;

public class ClavesApiGen2Tests : BunitContext
{
    public ClavesApiGen2Tests() => JSInterop.Mode = JSRuntimeMode.Loose;
    private sealed class Mediador : IMediator
    {
        public ListaSegura<object> Enviadas { get; } = [];
        public List<(object Peticion, CancellationToken Token)> Tokens { get; } = [];
        public TaskCompletionSource? EsperaRevocacion { get; set; }
        public Queue<TaskCompletionSource> EsperasGeneracion { get; } = [];
        public Queue<string> ClavesGeneradas { get; } = [];
        public string? FallaGenerarCon { get; set; }
        public Exception? FalloAlCargarClaves { get; set; }
        public IReadOnlyList<DelegacionDto>? Delegaciones { get; set; }
        /// <summary>Lista completa de claves cuando un test necesita más de una fila (atajos j/k).</summary>
        public IReadOnlyList<ClaveApiDto>? Claves { get; set; }
        public Guid DelegacionId { get; set; }
        public Guid ClaveId { get; set; }
        public async Task<T> Send<T>(IRequest<T> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request); Tokens.Add((request, cancellationToken));
            if (request is RevocarClaveApiCommand && EsperaRevocacion is not null) await EsperaRevocacion.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (request is GenerarClaveApiCommand && EsperasGeneracion.TryDequeue(out var esperaGeneracion)) await esperaGeneracion.Task.WaitAsync(TimeSpan.FromSeconds(10));
            object respuesta = request switch
            {
                ObtenerDelegacionesQuery => Delegaciones ?? [Delegacion(DelegacionId)],
                ObtenerClavesApiQuery when FalloAlCargarClaves is { } fallo => throw fallo,
                ObtenerClavesApiQuery => Claves ?? new[] { Clave(ClaveId) },
                GenerarClaveApiCommand when FallaGenerarCon is { } motivo => Result.Fallo<ClaveApiGeneradaDto>(Error.Crear("claveapi.rechazada", motivo)),
                GenerarClaveApiCommand => Result.Exito(new ClaveApiGeneradaDto(ClaveId, ClavesGeneradas.TryDequeue(out var claveGenerada) ? claveGenerada : string.Concat("tlv_", new string('x', 32)), "tlv_xxxxxx")),
                RevocarClaveApiCommand => Result.Exito(),
                _ => throw new NotSupportedException()
            };
            return (T)respuesta;
        }
        public Task Send<T>(T request, CancellationToken cancellationToken = default) where T : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);
        public IAsyncEnumerable<T> CreateStream<T>(IStreamRequest<T> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<T>(T notification, CancellationToken cancellationToken = default) where T : INotification => Task.CompletedTask;
    }

    private static DelegacionDto Delegacion(Guid id, string nombre = "Organización Uno") => new(id, Guid.NewGuid(), "TALVEG", Guid.NewGuid(), nombre, true, true, DateTime.UtcNow, [], PropositoDelegacion.Soporte, null, null);
    private static ClaveApiDto Clave(Guid id) => new(id, "Integración ERP", "tlv_xxxxxx", DateTime.UtcNow, null, true, DateTime.UtcNow.AddDays(30));
    // Las delegaciones se leen en OnInitializedAsync: configurarlas después de renderizar no llega al componente.
    private (IRenderedComponent<ClavesApi> Cut, Mediador Mediador) Renderizar(Action<Mediador>? configurar = null)
    {
        var mediator = new Mediador { DelegacionId = Guid.NewGuid(), ClaveId = Guid.NewGuid() };
        configurar?.Invoke(mediator);
        Services.AddScoped<IMediator>(_ => mediator); Services.AddScoped<ToastService>();
        Services.AddLocalization(); // ModalFormulario (kit de «Generar clave») localiza sus textos comunes
        return (Render<ClavesApi>(), mediator);
    }
    private static Task Seleccionar(IRenderedComponent<ClavesApi> cut, Guid id) => cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = id.ToString() });

    [Fact]
    public async Task Si_falla_la_carga_de_claves_registra_la_delegacion_y_el_diagnostico()
    {
        var registro = Services.CapturarRegistroM9<ClavesApi>();
        var (cut, mediador) = Renderizar(m =>
            m.FalloAlCargarClaves = new InvalidOperationException(ComprobacionDeRegistroM9.CorreoDePrueba));

        await Seleccionar(cut, mediador.DelegacionId);

        registro.ComprobarDiagnostico(LogLevel.Error, typeof(InvalidOperationException), "Error al cargar las claves API de la delegación",
            $"DelegacionId={mediador.DelegacionId}");
    }

    [Fact]
    public async Task Lista_muestra_datos_del_dto_y_no_la_clave_completa()
    {
        var (cut, mediator) = Renderizar();
        await Seleccionar(cut, mediator.DelegacionId);
        var filas = cut.FindAll("tbody tr");
        filas.Should().ContainSingle("control positivo: el instrumento debe observar la lista").Which.TextContent.Should().Contain("Integración ERP");
        filas.Should().OnlyContain(f => f.TextContent.Contains("tlv_xxxxxx…"), "la lista solo expone el prefijo visible");
    }

    [Fact]
    public async Task Generar_rechazado_por_el_servidor_deja_el_modal_abierto_con_el_motivo_en_el_aviso_fijo_y_escribir_lo_quita()
    {
        var (cut, mediator) = Renderizar(m => m.FallaGenerarCon = "Ya existe una clave con ese nombre.");
        await Seleccionar(cut, mediator.DelegacionId);
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar clave").ClickAsync(new MouseEventArgs());
        cut.FindAll("[role=dialog] [role=alert]").Should().BeEmpty("control positivo: antes del intento no hay aviso");

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar").ClickAsync(new MouseEventArgs());

        mediator.Enviadas.OfType<GenerarClaveApiCommand>().Should().ContainSingle("control positivo: se intentó");
        cut.Find("[role=dialog] [role=alert]").TextContent.Trim().Should().Be("Ya existe una clave con ese nombre.");
        cut.FindAll("[role=dialog] .modal-cuerpo [role=alert]").Should().BeEmpty("el aviso va fuera del cuerpo desplazable (D-20)");

        await cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Nombre").Find("input").InputAsync(new ChangeEventArgs { Value = "Otro" });
        cut.FindAll("[role=dialog] [role=alert]").Should().BeEmpty("el motivo era del intento anterior");
    }

    [Fact]
    public async Task Revocar_no_envia_comando_hasta_confirmar_y_usa_la_clave_de_la_fila()
    {
        var (cut, mediator) = Renderizar();
        await Seleccionar(cut, mediator.DelegacionId);
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Revocar").ClickAsync(new MouseEventArgs());
        mediator.Enviadas.OfType<RevocarClaveApiCommand>().Should().BeEmpty();
        var dialogo = cut.FindComponent<DialogoConfirmacion>();
        await cut.InvokeAsync(() => dialogo.Instance.OnConfirmar.InvokeAsync());
        mediator.Enviadas.OfType<RevocarClaveApiCommand>().Should().ContainSingle("control positivo: debe haberse enviado un comando").Which.Should().Be(new RevocarClaveApiCommand(mediator.DelegacionId, mediator.ClaveId));
    }

    [Fact]
    public async Task Guarda_del_panel_bloquea_dos_entradas_por_el_callback_del_hijo()
    {
        var (cut, mediator) = Renderizar(); mediator.EsperaRevocacion = new TaskCompletionSource();
        Task? primera = null; Task? segunda = null;
        try
        {
            await Seleccionar(cut, mediator.DelegacionId);
            await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Revocar").ClickAsync(new MouseEventArgs());
            var dialogo = cut.FindComponent<DialogoConfirmacion>();
            primera = cut.InvokeAsync(() => dialogo.Instance.OnConfirmar.InvokeAsync());
            segunda = cut.InvokeAsync(() => dialogo.Instance.OnConfirmar.InvokeAsync());
            mediator.Enviadas.OfType<RevocarClaveApiCommand>().Should().ContainSingle("control positivo: la primera entrada debe haber llegado al panel");
            await cut.InvokeAsync(() => mediator.EsperaRevocacion.SetResult());
            await primera.WaitAsync(TimeSpan.FromSeconds(10)); await segunda.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            mediator.EsperaRevocacion.TrySetResult();
            if (primera is not null) await primera.WaitAsync(TimeSpan.FromSeconds(10));
            if (segunda is not null) await segunda.WaitAsync(TimeSpan.FromSeconds(10));
            await DisposeComponentsAsync();
        }
    }

    [Fact]
    public async Task Cambiar_de_organizacion_reinicia_la_operacion_en_curso_y_no_deja_el_dialogo_anterior()
    {
        var (cut, mediator) = Renderizar(); mediator.EsperaRevocacion = new TaskCompletionSource();
        Task? confirmacion = null;
        try
        {
            await Seleccionar(cut, mediator.DelegacionId);
            await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Revocar").ClickAsync(new MouseEventArgs());
            confirmacion = cut.InvokeAsync(() => cut.FindComponent<DialogoConfirmacion>().Instance.OnConfirmar.InvokeAsync());
            mediator.Enviadas.OfType<RevocarClaveApiCommand>().Should().ContainSingle("control positivo: la revocación está en curso");
            await Seleccionar(cut, Guid.NewGuid());
            cut.FindComponents<DialogoConfirmacion>().Should().ContainSingle().Which.Instance.Visible.Should().BeFalse("el contexto nuevo no conserva la confirmación ni su bandera");
            await cut.InvokeAsync(() => mediator.EsperaRevocacion.SetResult());
            await confirmacion.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            mediator.EsperaRevocacion.TrySetResult();
            if (confirmacion is not null) await confirmacion.WaitAsync(TimeSpan.FromSeconds(10));
            await DisposeComponentsAsync();
        }
    }

    [Fact]
    public async Task Consultas_llevan_token_del_ciclo_comandos_no_y_dispose_lo_cancela()
    {
        var (cut, mediator) = Renderizar();
        await Seleccionar(cut, mediator.DelegacionId);
        var consultas = mediator.Tokens.Where(t => t.Peticion is ObtenerDelegacionesQuery or ObtenerClavesApiQuery).Select(t => t.Token).ToList();
        consultas.Should().NotBeEmpty("control positivo: se observaron consultas");
        consultas.Should().OnlyContain(t => t.CanBeCanceled);
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Revocar").ClickAsync(new MouseEventArgs());
        await cut.InvokeAsync(() => cut.FindComponent<DialogoConfirmacion>().Instance.OnConfirmar.InvokeAsync());
        mediator.Tokens.Where(t => t.Peticion is RevocarClaveApiCommand).Should().ContainSingle("control positivo: se observó el comando").Which.Token.CanBeCanceled.Should().BeFalse();
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar clave").ClickAsync(new MouseEventArgs());
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar").ClickAsync(new MouseEventArgs());
        mediator.Tokens.Where(t => t.Peticion is GenerarClaveApiCommand).Should().ContainSingle("control positivo: se observó el comando").Which.Token.CanBeCanceled.Should().BeFalse();
        var token = consultas[0];
        await CierreDePagina.CerrarPaginaAsync(cut, this);
        token.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task Dispose_borra_los_datos_sensibles_del_estado_del_componente()
    {
        var (cut, mediator) = Renderizar();
        var claveEnClaro = string.Concat("tlv_", new string('z', 32));
        var campos = typeof(ClavesApi).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        // bUnit deja de exponer cut.Instance tras retirar el componente: se captura antes.
        var instancia = cut.Instance;
        campos.Single(c => c.Name == "_claveGenerada").SetValue(instancia, claveEnClaro);
        campos.Single(c => c.Name == "_nombreNuevaClave").SetValue(instancia, "Nombre pendiente");
        campos.Single(c => c.Name == "_claveARevocar").SetValue(instancia, Clave(mediator.ClaveId));
        campos.Single(c => c.Name == "_claveGenerada").GetValue(instancia).Should().Be(claveEnClaro, "control positivo: el campo se escribió");
        await CierreDePagina.CerrarPaginaAsync(cut, this);
        campos.Single(c => c.Name == "_claveGenerada").GetValue(instancia).Should().BeNull();
        campos.Single(c => c.Name == "_nombreNuevaClave").GetValue(instancia).Should().BeNull();
        campos.Single(c => c.Name == "_claveARevocar").GetValue(instancia).Should().BeNull();
    }

    [Fact]
    public async Task Generacion_antigua_de_A_tras_B_y_A_no_muestra_la_clave_ni_altera_la_operacion_nueva()
    {
        var organizacionA = Guid.NewGuid(); var organizacionB = Guid.NewGuid();
        var (cut, mediator) = Renderizar(m => m.Delegaciones = [Delegacion(organizacionA, "Organización A"), Delegacion(organizacionB, "Organización B")]);
        var esperaAntigua = new TaskCompletionSource(); var esperaNueva = new TaskCompletionSource();
        var claveAntigua = string.Concat("tlv_", new string('a', 32));
        mediator.EsperasGeneracion.Enqueue(esperaAntigua); mediator.EsperasGeneracion.Enqueue(esperaNueva);
        mediator.ClavesGeneradas.Enqueue(claveAntigua); mediator.ClavesGeneradas.Enqueue(string.Concat("tlv_", new string('b', 32)));
        Task? primera = null; Task? segunda = null;
        try
        {
            await Seleccionar(cut, organizacionA);
            await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar clave").ClickAsync(new MouseEventArgs());
            primera = cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar").ClickAsync(new MouseEventArgs());
            mediator.Enviadas.OfType<GenerarClaveApiCommand>().Should().ContainSingle("control positivo: la generación antigua está en curso");
            await Seleccionar(cut, organizacionB); await Seleccionar(cut, organizacionA);
            await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar clave").ClickAsync(new MouseEventArgs());
            segunda = cut.FindAll("button.boton-espera-boton").Single().ClickAsync(new MouseEventArgs());
            mediator.Enviadas.OfType<GenerarClaveApiCommand>().Should().HaveCount(2, "control positivo: la generación nueva está en curso");
            await cut.InvokeAsync(() => esperaAntigua.SetResult()); await primera.WaitAsync(TimeSpan.FromSeconds(10));
            cut.Markup.Should().NotContain(claveAntigua, "la clave antigua no se revela tras volver a A");
            cut.FindAll("button.boton-espera-boton").Single().HasAttribute("disabled").Should().BeTrue("la generación nueva sigue en curso");
            Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle(m => m.Tono == TonoToast.Advertencia && m.Mensaje == "Se generó una clave para «Organización A», pero no se mostrará porque cambiaste de organización. Revócala y genera otra.");
            await cut.InvokeAsync(() => esperaNueva.SetResult()); await segunda.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            esperaAntigua.TrySetResult(); esperaNueva.TrySetResult();
            if (primera is not null) await primera.WaitAsync(TimeSpan.FromSeconds(10));
            if (segunda is not null) await segunda.WaitAsync(TimeSpan.FromSeconds(10));
            await DisposeComponentsAsync();
        }
    }

    [Fact]
    public async Task Revocacion_antigua_de_A_tras_B_y_A_no_cierra_ni_altera_la_operacion_nueva()
    {
        var organizacionA = Guid.NewGuid(); var organizacionB = Guid.NewGuid();
        var (cut, mediator) = Renderizar(m => m.Delegaciones = [Delegacion(organizacionA, "Organización A"), Delegacion(organizacionB, "Organización B")]);
        var esperaAntigua = new TaskCompletionSource(); var esperaNueva = new TaskCompletionSource();
        Task? primera = null; Task? segunda = null;
        try
        {
            mediator.EsperaRevocacion = esperaAntigua;
            await Seleccionar(cut, organizacionA);
            await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Revocar").ClickAsync(new MouseEventArgs());
            primera = cut.InvokeAsync(() => cut.FindComponent<DialogoConfirmacion>().Instance.OnConfirmar.InvokeAsync());
            mediator.Enviadas.OfType<RevocarClaveApiCommand>().Should().ContainSingle("control positivo: la revocación antigua está en curso");
            await Seleccionar(cut, organizacionB); await Seleccionar(cut, organizacionA);
            mediator.EsperaRevocacion = esperaNueva;
            await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Revocar").ClickAsync(new MouseEventArgs());
            segunda = cut.InvokeAsync(() => cut.FindComponent<DialogoConfirmacion>().Instance.OnConfirmar.InvokeAsync());
            mediator.Enviadas.OfType<RevocarClaveApiCommand>().Should().HaveCount(2, "control positivo: la revocación nueva está en curso");
            await cut.InvokeAsync(() => esperaAntigua.SetResult()); await primera.WaitAsync(TimeSpan.FromSeconds(10));
            cut.FindComponent<DialogoConfirmacion>().Instance.Visible.Should().BeTrue("la revocación antigua no cierra el diálogo nuevo");
            cut.FindComponent<DialogoConfirmacion>().Instance.EnProgreso.Should().BeTrue("la revocación nueva sigue en curso");
            Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle(m => m.Tono == TonoToast.Advertencia && m.Mensaje == "Clave revocada en «Organización A», pero no se actualizó la pantalla porque cambiaste de organización.");
            await cut.InvokeAsync(() => esperaNueva.SetResult()); await segunda.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            esperaAntigua.TrySetResult(); esperaNueva.TrySetResult();
            if (primera is not null) await primera.WaitAsync(TimeSpan.FromSeconds(10));
            if (segunda is not null) await segunda.WaitAsync(TimeSpan.FromSeconds(10));
            await DisposeComponentsAsync();
        }
    }

    // ---------------------------------------------------------------- atajos de lista (I-13)

    private static Task Atajo(IRenderedComponent<ClavesApi> cut, string tecla) =>
        cut.InvokeAsync(() => cut.FindComponent<AtajosListaTeclado>().Instance.RecibirAtajo(tecla));

    private static List<string> NombresEnfocados(IRenderedComponent<ClavesApi> cut) =>
        cut.FindAll("tbody tr.fila-enfocada").Select(f => f.QuerySelector(".claves-api-nombre")!.TextContent.Trim()).ToList();

    private static ClaveApiDto ClaveLlamada(string nombre) =>
        new(Guid.NewGuid(), nombre, "tlv_xxxxxx", DateTime.UtcNow, null, true, DateTime.UtcNow.AddDays(30));

    /// <summary>
    /// I-13: la tabla de claves nunca tuvo recorrido por teclado. "j" y "k" la
    /// recorren, con tope en las dos puntas.
    /// </summary>
    [Fact]
    public async Task j_y_k_recorren_las_claves_emitidas()
    {
        var (cut, mediator) = Renderizar(m => m.Claves = [ClaveLlamada("Integración ERP"), ClaveLlamada("Portal del cliente")]);
        await Seleccionar(cut, mediator.DelegacionId);

        NombresEnfocados(cut).Should().BeEmpty();

        await Atajo(cut, "j");
        NombresEnfocados(cut).Should().Equal(["Integración ERP"]);

        await Atajo(cut, "j");
        NombresEnfocados(cut).Should().Equal(["Portal del cliente"]);

        await Atajo(cut, "j");
        NombresEnfocados(cut).Should().Equal(["Portal del cliente"], "la última fila es el tope");

        await Atajo(cut, "k");
        NombresEnfocados(cut).Should().Equal(["Integración ERP"]);

        await Atajo(cut, "k");
        NombresEnfocados(cut).Should().Equal(["Integración ERP"], "la primera fila es el otro tope");
    }

    /// <summary>
    /// Hueco declarado: aquí NO hay "Enter" ni "x". Una clave no tiene ficha
    /// que abrir y su única acción de fila es revocarla, que es destructiva:
    /// atar "Enter" a una revocación sería lo contrario de lo que la tecla
    /// significa en el resto del producto. Este test fija que no pasa nada —ni
    /// diálogo de revocación, ni comando enviado—.
    /// </summary>
    [Theory]
    [InlineData("Enter")]
    [InlineData("x")]
    public async Task Ni_Enter_ni_x_hacen_nada_sobre_una_clave(string tecla)
    {
        var (cut, mediator) = Renderizar(m => m.Claves = [ClaveLlamada("Integración ERP"), ClaveLlamada("Portal del cliente")]);
        await Seleccionar(cut, mediator.DelegacionId);
        await Atajo(cut, "j");

        await Atajo(cut, tecla);

        NombresEnfocados(cut).Should().Equal(["Integración ERP"], "el foco no se mueve");
        cut.FindAll("[role=dialog]").Should().BeEmpty("ninguna de las dos teclas abre la confirmación de revocar");
        mediator.Enviadas.OfType<RevocarClaveApiCommand>().Should().BeEmpty();
    }

    /// <summary>Cambiar de organización descarta el foco: la lista que había ya no es la que se ve.</summary>
    [Fact]
    public async Task Cambiar_de_organizacion_descarta_el_foco()
    {
        var otraDelegacionId = Guid.NewGuid();
        var (cut, mediator) = Renderizar(m =>
        {
            m.DelegacionId = Guid.NewGuid();
            m.Claves = [ClaveLlamada("Integración ERP"), ClaveLlamada("Portal del cliente")];
        });
        mediator.Delegaciones = [Delegacion(mediator.DelegacionId), Delegacion(otraDelegacionId, "Organización Dos")];
        await Seleccionar(cut, mediator.DelegacionId);
        await Atajo(cut, "j");
        NombresEnfocados(cut).Should().Equal(["Integración ERP"]);

        await Seleccionar(cut, otraDelegacionId);

        NombresEnfocados(cut).Should().BeEmpty();
    }

    // ---------------------------------------------------------------- S3: ¿Descartar cambios?

    /// <summary>
    /// S3: el modal «Generar clave» tiene un campo (el nombre); cerrarlo con la X con el nombre escrito
    /// pregunta antes de tirarlo, y «Descartar cambios» vacía el nombre para que reabrirlo no arrastre
    /// el borrador.
    /// </summary>
    [Fact]
    public async Task Cerrar_Generar_clave_con_el_nombre_escrito_pregunta_y_descartar_lo_vacia()
    {
        Services.AddLocalization();
        var (cut, mediator) = Renderizar();
        await Seleccionar(cut, mediator.DelegacionId);

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar clave").ClickAsync(new MouseEventArgs());
        await cut.Find(".modal-cerrar").ClickAsync(new MouseEventArgs());
        cut.FindAll(".modal-contenido").Should().BeEmpty("sin nombre escrito no se pregunta: cierra");

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar clave").ClickAsync(new MouseEventArgs());
        var campo = cut.FindComponent<CampoTexto>();
        await cut.InvokeAsync(() => campo.Instance.ValorChanged.InvokeAsync("Integración con el ERP"));
        await cut.Find(".modal-cerrar").ClickAsync(new MouseEventArgs());

        cut.FindAll("h2").Any(h => h.TextContent.Trim() == "¿Descartar cambios?").Should().BeTrue("con el nombre escrito, la X pregunta");
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Descartar cambios").ClickAsync(new MouseEventArgs());
        cut.FindAll(".modal-contenido").Should().BeEmpty("«Descartar cambios» cierra");

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar clave").ClickAsync(new MouseEventArgs());
        await cut.Find(".modal-cerrar").ClickAsync(new MouseEventArgs());
        cut.FindAll(".modal-contenido").Should().BeEmpty("el borrador descartado no vuelve al reabrir: no hay nada que preguntar");
    }

    /// <summary>«Cancelar» cierra como la X (D-05): con el nombre escrito pregunta, no lo tira en silencio.</summary>
    [Fact]
    public async Task Cancelar_en_Generar_clave_con_el_nombre_escrito_pregunta_antes_de_descartar()
    {
        Services.AddLocalization();
        var (cut, mediator) = Renderizar();
        await Seleccionar(cut, mediator.DelegacionId);
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar clave").ClickAsync(new MouseEventArgs());
        var campo = cut.FindComponent<CampoTexto>();
        await cut.InvokeAsync(() => campo.Instance.ValorChanged.InvokeAsync("Integración con el ERP"));

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Cancelar").ClickAsync(new MouseEventArgs());

        cut.FindAll("h2").Any(h => h.TextContent.Trim() == "¿Descartar cambios?").Should().BeTrue();
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Seguir editando").ClickAsync(new MouseEventArgs());
        cut.FindAll(".modal-contenido").Should().ContainSingle("«Seguir editando» conserva el modal y el nombre");
        cut.FindComponent<CampoTexto>().Instance.Valor.Should().Be("Integración con el ERP", "«Seguir editando» conserva el nombre");
    }

    /// <summary>Con la generación en curso el cierre se ignora; preguntar «¿Descartar cambios?» y luego no cerrar sería peor.</summary>
    [Fact]
    public async Task Con_la_generacion_en_curso_la_X_no_pregunta()
    {
        Services.AddLocalization();
        var (cut, mediator) = Renderizar();
        var espera = new TaskCompletionSource();
        mediator.EsperasGeneracion.Enqueue(espera);
        await Seleccionar(cut, mediator.DelegacionId);
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar clave").ClickAsync(new MouseEventArgs());
        var campo = cut.FindComponent<CampoTexto>();
        await cut.InvokeAsync(() => campo.Instance.ValorChanged.InvokeAsync("Integración con el ERP"));
        var generacion = cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar").ClickAsync(new MouseEventArgs());

        try
        {
            mediator.Enviadas.OfType<GenerarClaveApiCommand>().Should().ContainSingle("control positivo: la generación está en curso");
            await cut.Find(".modal-cerrar").ClickAsync(new MouseEventArgs());

            cut.FindAll("h2").Any(h => h.TextContent.Trim() == "¿Descartar cambios?").Should().BeFalse("con la generación en curso no se pregunta");
        }
        finally
        {
            espera.TrySetResult();
            await generacion.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task Generar_envia_el_motivo_y_como_caducidad_el_inicio_del_dia_siguiente_en_hora_peninsular()
    {
        var (cut, mediator) = Renderizar();
        await Seleccionar(cut, mediator.DelegacionId);
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar clave").ClickAsync(new MouseEventArgs());
        var dia = DiaDeNegocio.Hoy().AddDays(30);

        await Campo(cut, "Nombre").InputAsync(new ChangeEventArgs { Value = "Integración ERP" });
        await Campo(cut, "Motivo de la emisión").InputAsync(new ChangeEventArgs { Value = "Alta del conector del ERP" });
        await Campo(cut, "Válida hasta").InputAsync(new ChangeEventArgs { Value = dia.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) });
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar").ClickAsync(new MouseEventArgs());

        var enviado = mediator.Enviadas.OfType<GenerarClaveApiCommand>().Should().ContainSingle().Subject;
        enviado.Motivo.Should().Be("Alta del conector del ERP");
        enviado.CaducaEnUtc.Should().Be(DiaDeNegocio.InicioEnUtc(dia.AddDays(1)),
            "la fecha elegida vale entera en hora peninsular: caduca al empezar el día siguiente en Madrid");
        enviado.CaducaEnUtc!.Value.Kind.Should().Be(DateTimeKind.Utc, "el validador rechaza una caducidad que no esté en UTC");
        DiaDeNegocio.De(enviado.CaducaEnUtc.Value.AddTicks(-1)).Should().Be(dia, "el último instante válido cae en el día elegido");
    }

    [Fact]
    public async Task Sin_caducidad_elegida_el_comando_sale_sin_fecha_para_que_lo_rechace_el_servidor()
    {
        var (cut, mediator) = Renderizar();
        await Seleccionar(cut, mediator.DelegacionId);
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar clave").ClickAsync(new MouseEventArgs());

        await Campo(cut, "Nombre").InputAsync(new ChangeEventArgs { Value = "Integración ERP" });
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar").ClickAsync(new MouseEventArgs());

        mediator.Enviadas.OfType<GenerarClaveApiCommand>().Should().ContainSingle()
            .Which.CaducaEnUtc.Should().BeNull("la página no inventa una caducidad por omisión");
    }

    // El 31/12/9999 es una fecha válida para el campo, pero la clave caduca al empezar el
    // día siguiente, que no existe; antes AddDays lanzaba. No se emite (sería una clave sin fin) y se dice en el formulario.
    [Fact]
    public async Task Con_la_caducidad_en_el_ultimo_dia_representable_no_se_emite_ni_lanza()
    {
        var (cut, mediator) = Renderizar();
        await Seleccionar(cut, mediator.DelegacionId);
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar clave").ClickAsync(new MouseEventArgs());
        await Campo(cut, "Nombre").InputAsync(new ChangeEventArgs { Value = "Integración ERP" });
        await Campo(cut, "Motivo de la emisión").InputAsync(new ChangeEventArgs { Value = "Alta del conector del ERP" });

        await Campo(cut, "Válida hasta").InputAsync(new ChangeEventArgs { Value = "31/12/9999" });
        await Campo(cut, "Válida hasta").BlurAsync(new FocusEventArgs());
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar").ClickAsync(new MouseEventArgs());

        mediator.Enviadas.OfType<GenerarClaveApiCommand>().Should().BeEmpty();
        // El texto de ayuda del modal ya dice «como máximo dentro de 364 días»: se mira el aviso del formulario, no el Markup.
        var aviso = cut.FindComponents<ModalFormulario>().Single(m => m.Instance.Visible).Instance.MensajeError;
        aviso.Should().StartWith("Elige hasta qué día vale la clave").And.Contain("364 días");
        aviso.Should().NotContain("no es una fecha válida", "la fecha está bien escrita: no es un aviso de formato");
    }

    // Borrar el texto a medias no cambia el valor (sigue «»): solo el cambio de estado del campo puede retirar el aviso.
    [Fact]
    public async Task Al_borrar_la_caducidad_a_medias_se_retira_el_aviso_de_que_no_es_una_fecha()
    {
        var (cut, mediator) = Renderizar();
        await Seleccionar(cut, mediator.DelegacionId);
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar clave").ClickAsync(new MouseEventArgs());
        await Campo(cut, "Nombre").InputAsync(new ChangeEventArgs { Value = "Integración ERP" });
        await Campo(cut, "Motivo de la emisión").InputAsync(new ChangeEventArgs { Value = "Alta del conector del ERP" });
        await Campo(cut, "Válida hasta").InputAsync(new ChangeEventArgs { Value = "15/03" });
        await Campo(cut, "Válida hasta").BlurAsync(new FocusEventArgs());
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar").ClickAsync(new MouseEventArgs());
        cut.FindComponents<ModalFormulario>().Single(m => m.Instance.Visible).Instance.MensajeError
            .Should().StartWith("La caducidad no es una fecha válida", "control positivo: el aviso estaba");

        await Campo(cut, "Válida hasta").InputAsync(new ChangeEventArgs { Value = "" });

        cut.FindComponents<ModalFormulario>().Single(m => m.Instance.Visible).Instance.MensajeError.Should().BeNull();
    }

    // CampoFecha entrega «» mientras lo escrito no es una fecha entera: sin el bloqueo, «15/03» saldría como una clave
    // sin la caducidad que la persona cree haber puesto. Al corregirla, se emite con la fecha.
    [Theory]
    [InlineData("15/03")]
    [InlineData("1/2/26")]
    [InlineData("31/02/2026")]
    public async Task Con_la_caducidad_a_medias_o_imposible_no_se_emite_la_clave(string tecleado)
    {
        var (cut, mediator) = Renderizar();
        await Seleccionar(cut, mediator.DelegacionId);
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar clave").ClickAsync(new MouseEventArgs());
        await Campo(cut, "Nombre").InputAsync(new ChangeEventArgs { Value = "Integración ERP" });
        await Campo(cut, "Motivo de la emisión").InputAsync(new ChangeEventArgs { Value = "Alta del conector del ERP" });

        await Campo(cut, "Válida hasta").InputAsync(new ChangeEventArgs { Value = tecleado });
        await Campo(cut, "Válida hasta").BlurAsync(new FocusEventArgs());
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar").ClickAsync(new MouseEventArgs());

        mediator.Enviadas.OfType<GenerarClaveApiCommand>().Should().BeEmpty("el campo muestra que la caducidad no es una fecha");
        cut.Find(".campo-mensaje-error").TextContent.Should().Contain("dd/mm/aaaa");
        cut.Markup.Should().Contain("La caducidad no es una fecha válida");

        var dia = DiaDeNegocio.Hoy().AddDays(30);
        await Campo(cut, "Válida hasta").InputAsync(new ChangeEventArgs { Value = dia.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) });
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Generar").ClickAsync(new MouseEventArgs());

        mediator.Enviadas.OfType<GenerarClaveApiCommand>().Should().ContainSingle()
            .Which.CaducaEnUtc.Should().Be(DiaDeNegocio.InicioEnUtc(dia.AddDays(1)), "corregida, la caducidad es la escrita");
    }

    [Fact]
    public async Task La_lista_muestra_la_caducidad_y_marca_como_caducada_la_clave_vencida()
    {
        // La lista muestra el último día válido aunque la clave caduque al empezar el siguiente en Madrid.
        var ahora = DateTime.UtcNow;
        var ultimoDia = DiaDeNegocio.De(ahora).AddDays(30);
        var vigente = new ClaveApiDto(Guid.NewGuid(), "ERP vigente", "tlv_aaaaaa", ahora, null, true, DiaDeNegocio.InicioEnUtc(ultimoDia.AddDays(1)));
        var vencida = new ClaveApiDto(Guid.NewGuid(), "ERP vencido", "tlv_bbbbbb", ahora.AddDays(-60), null, true, ahora.AddDays(-1));
        var (cut, mediator) = Renderizar(m => m.Claves = [vigente, vencida]);
        await Seleccionar(cut, mediator.DelegacionId);

        cut.FindAll("thead th").Select(th => th.TextContent.Trim()).Should().Contain("Válida hasta")
            .And.NotContain(th => th.Contains("UTC"), "la lista muestra días en hora peninsular");
        var filas = cut.FindAll("tbody tr");
        filas.Should().HaveCount(2, "control positivo: el instrumento observa las dos claves");
        var filaVigente = filas.Single(f => f.TextContent.Contains("ERP vigente"));
        filaVigente.TextContent.Should().Contain(ultimoDia.ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture)).And.Contain("Activa");
        filas.Single(f => f.TextContent.Contains("ERP vencido")).QuerySelector("[data-pieza=pastilla]")!.TextContent.Trim()
            .Should().Be("Caducada");
    }

    private static AngleSharp.Dom.IElement Campo(IRenderedComponent<ClavesApi> cut, string etiqueta) =>
        cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == etiqueta).Find("input");
}
