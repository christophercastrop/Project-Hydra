using System.Globalization;
using System.Reflection;
using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Centros;
using CaeManager.Application.Centros.Commands.CrearCanalGestion;
using CaeManager.Application.Centros.Commands.EditarCanalGestion;
using CaeManager.Application.Centros.Queries.ObtenerCanalesGestionDeCentro;
using CaeManager.Application.Centros.Queries.ObtenerCentroPorId;
using CaeManager.Application.Centros.Queries.ObtenerEstadoCentro;
using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Integraciones.Queries.ObtenerProveedoresPlataformaCae;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacion;
using CaeManager.Application.Reclamaciones.Queries.ObtenerUltimaReclamacionCliente;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Centros.Components;
using FluentAssertions;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Web.Tests;

/// <summary>
/// La lectura no devuelve una dirección que pueda llevar credenciales. Editar ese acceso no puede borrarla sin querer: el
/// formulario lo dice y solo la cambia si se escribe otra o se marca quitarla.
/// </summary>
public class CentroWorkspacePanelCanalDireccionOcultaTests : BunitContext
{
    private const string Guardada = "https://portal.example.test/centro";
    private const string Otra = "https://otro.example.test/centro";
    private const string Aviso = "Se conserva si no escribes otra ni la quitas";
    private const string CasillaQuitar = "[data-quitar-direccion]";
    private const string CasillaCredenciales = "[data-cambiar-credenciales]";

    private readonly Guid _plataformaGuardada = Guid.NewGuid();
    private static readonly ProveedorPlataformaCaeListaDto[] Catalogo = [new(Guid.NewGuid(), "CATALOGO", "Del catálogo", null, true, [])];
    private readonly ResolucionFalsa _resolucion = new();

    private sealed class MediatorFalso(CentroDetalleDto detalle, CanalGestionResumenDto canal) : IMediator
    {
        /// <summary>Lo que el validador contesta al guardar un acceso; sin él, el guardado sale bien.</summary>
        public string? Rechazo { get; set; }

        /// <summary>El guardado de un acceso no contesta hasta que acaba.</summary>
        public Task<Result> RespuestaAlEditar { get; set; } = Task.FromResult(Result.Exito());

        public Task<Result<Guid>> RespuestaAlCrear { get; set; } = Task.FromResult(Result.Exito(Guid.NewGuid()));

        public ListaSegura<object> Enviadas { get; } = [];

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            if (Rechazo is not null && request is EditarCanalGestionCommand or CrearCanalGestionCommand)
                throw new ValidationException([new ValidationFailure("UrlAcceso", Rechazo)]);

            object? valor = request switch
            {
                ObtenerCentroPorIdQuery => detalle,
                ObtenerUltimaReclamacionClienteQuery => null,
                ObtenerLoteReclamacionQuery => Array.Empty<LoteReclamacionClienteDto>(),
                ObtenerEstadoCentroQuery => null,
                ObtenerCanalesGestionDeCentroQuery => (IReadOnlyList<CanalGestionResumenDto>)[canal],
                ObtenerProveedoresPlataformaCaeQuery => (IReadOnlyList<ProveedorPlataformaCaeListaDto>)Catalogo,
                EditarCanalGestionCommand => await RespuestaAlEditar,
                CrearCanalGestionCommand => await RespuestaAlCrear,
                _ => throw new NotSupportedException($"Consulta no prevista en este test: {request.GetType().Name}.")
            };
            return (TResponse)valor!;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            Task.CompletedTask;

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            Task.FromResult<object?>(null);

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    private sealed class UsuarioActualFalso : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("GestorCae");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private sealed class ResolucionFalsa : IResolucionProveedorPlataformaCaeService
    {
        /// <summary>Lo que se reconoce en cualquier dirección. Sin tocarlo, nada.</summary>
        public Task<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>> PorUrl { get; set; } =
            Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>([]);

        /// <summary>El token de cada consulta, en orden.</summary>
        public List<CancellationToken> Consultas { get; } = [];

        /// <summary>Como la base de datos, la consulta acaba al cancelarla. Sin tocarlo, la respuesta llega tarde aunque ya no se espere.</summary>
        public bool AtiendeLaCancelacion { get; set; }

        public Task<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>> ResolverPorUrlAsync(string url, CancellationToken cancellationToken = default)
        {
            Consultas.Add(cancellationToken);
            return AtiendeLaCancelacion ? PorUrl.WaitAsync(cancellationToken) : PorUrl;
        }

        public Task<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>> ResolverPorDominioCorreoAsync(string email, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>([]);
    }

    private sealed class AlmacenArchivosQueNadieDebeTocar : IFileStorageService
    {
        private static Exception NoDeberia() => new NotSupportedException("Este test no sube archivos.");
        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) => throw NoDeberia();
        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) => throw NoDeberia();
        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) => throw NoDeberia();
    }

    private async Task<(IRenderedComponent<CentroWorkspacePanel> Cut, MediatorFalso Mediador)> AbrirEdicionAsync(string? url, bool oculta)
    {
        var (cut, mediador) = Pintar(url, oculta);
        await Boton(cut, "Editar").ClickAsync(new MouseEventArgs());
        await Control(cut, "Para qué sirve este acceso").InputAsync(new ChangeEventArgs { Value = "Otro nombre" });
        return (cut, mediador);
    }

    private (IRenderedComponent<CentroWorkspacePanel> Cut, MediatorFalso Mediador) Pintar(string? url, bool oculta, bool conPlataforma = true, int conAlgoAnotado = 0)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        this.ConRolDeEscritura();
        var centroId = Guid.NewGuid();
        var mediador = new MediatorFalso(
            new CentroDetalleDto(centroId, Guid.NewGuid(), "Refrielectric S.A.", Guid.NewGuid(), "Montajes Ebro S.L.",
                "Centro Logístico Norte", "C-001", null, null, null, Guid.NewGuid()),
            new CanalGestionResumenDto(Guid.NewGuid(), TipoCanalGestion.Plataforma, "Acceso principal", true,
                conPlataforma ? _plataformaGuardada : null, conPlataforma ? "Portal" : null,
                url, null, null, null, false, Guid.NewGuid(), oculta, conAlgoAnotado));
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddScoped<ICurrentUserService, UsuarioActualFalso>();
        Services.AddScoped<IFileStorageService, AlmacenArchivosQueNadieDebeTocar>();
        Services.AddScoped<IResolucionProveedorPlataformaCaeService>(_ => _resolucion);
        Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        Services.AddLocalization();

        var cut = Render<CentroWorkspacePanel>(p => p
            .Add(c => c.EntidadId, centroId)
            .Add(c => c.PestanaActiva, "plataforma"));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Acceso principal"));
        return (cut, mediador);
    }

    [Theory]
    [InlineData("correccion", MotivoCambioDeProveedor.CorreccionDeLaPlataforma, "se conserva")]
    [InlineData("cambio", MotivoCambioDeProveedor.CambioDePlataforma, "3 documentos de este acceso volverán a «Pendiente de subir»")]
    public async Task Cambiar_de_plataforma_pide_el_motivo_dice_cuantos_documentos_vuelven_y_lo_envia(
        string opcion, MotivoCambioDeProveedor motivo, string aviso)
    {
        var (cut, mediador) = Pintar(Guardada, oculta: false, conAlgoAnotado: 3);
        await Boton(cut, "Editar").ClickAsync(new MouseEventArgs());
        cut.FindAll("[data-pieza=motivo-plataforma]").Should().BeEmpty("con la misma plataforma no hay nada que preguntar");

        await Boton(cut, "¿No es correcta? Elegir manualmente").ClickAsync(new MouseEventArgs());
        var selector = cut.FindComponent<SelectorEntidad>();
        await cut.InvokeAsync(() => selector.Instance.ValorChanged.InvokeAsync(Catalogo[0].Id.ToString()));

        await cut.Find($"[data-motivo={opcion}]").ChangeAsync(new ChangeEventArgs { Value = "on" });
        cut.Find("[data-pieza=motivo-plataforma]").TextContent.Should().Contain(aviso);
        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle().Which.MotivoDelCambio.Should().Be(motivo);
    }

    [Fact]
    public async Task El_motivo_elegido_para_una_plataforma_no_vale_para_otra()
    {
        var (cut, mediador) = Pintar(Guardada, oculta: false, conAlgoAnotado: 3);
        await Boton(cut, "Editar").ClickAsync(new MouseEventArgs());
        await Boton(cut, "¿No es correcta? Elegir manualmente").ClickAsync(new MouseEventArgs());
        Task Elegir(Guid id) => cut.InvokeAsync(() => cut.FindComponent<SelectorEntidad>().Instance.ValorChanged.InvokeAsync(id.ToString()));

        await Elegir(Catalogo[0].Id);
        await cut.Find("[data-motivo=correccion]").ChangeAsync(new ChangeEventArgs { Value = "on" });
        await Elegir(Guid.NewGuid());

        cut.Find("[data-motivo=correccion]").HasAttribute("checked").Should().BeFalse();
        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());
        mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle().Which.MotivoDelCambio.Should().BeNull();
    }

    /// <summary>Al guardar el acceso, la pantalla que hay detrás vuelve a leer: sus acreditaciones pueden haber cambiado.</summary>
    [Fact]
    public async Task Guardar_el_acceso_avisa_a_la_pantalla_de_detras()
    {
        var (cut, _) = await AbrirEdicionAsync(Guardada, oculta: false);
        var avisos = new List<EntidadWorkspace>();
        Services.GetRequiredService<ContextWorkspaceService>().OnEntidadGuardada += (tipo, _) => avisos.Add(tipo);

        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        avisos.Should().Equal(EntidadWorkspace.Centro);
    }

    private static string TextoDe(IRenderedComponent<CentroWorkspacePanel> cut) => string.Concat(cut.Nodes.Select(n => n.TextContent));

    private static Task MarcarQuitarAsync(IRenderedComponent<CentroWorkspacePanel> cut) =>
        cut.Find(CasillaQuitar).ChangeAsync(new ChangeEventArgs { Value = true });

    private static IElement Control(IRenderedComponent<CentroWorkspacePanel> cut, string etiqueta) =>
        cut.Find("#" + cut.FindAll("label").Single(l => l.TextContent.Trim() == etiqueta).GetAttribute("for"));

    private static IElement Boton(IRenderedComponent<CentroWorkspacePanel> cut, string texto) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == texto);

    [Theory]
    // Oculta: sin escribir nada se conserva; solo se cambia si se escribe otra.
    [InlineData(null, true, null, false, null)]
    [InlineData(null, true, Otra, true, Otra)]
    // A la vista: sin tocarla se conserva, y vaciar el campo la vacía.
    [InlineData(Guardada, false, null, false, Guardada)]
    [InlineData(Guardada, false, Otra, true, Otra)]
    [InlineData(Guardada, false, "", true, null)]
    public async Task Guardar_solo_cambia_la_direccion_si_se_escribe_otra_o_se_vacia_la_que_se_ve(
        string? devuelta, bool oculta, string? escrita, bool cambia, string? enviada)
    {
        var (cut, mediador) = await AbrirEdicionAsync(devuelta, oculta);

        if (oculta)
            cut.Markup.Should().Contain(Aviso);
        else
            cut.Markup.Should().NotContain(Aviso);
        if (escrita is not null)
            await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = escrita });
        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        var comando = mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle().Subject;
        comando.EtiquetaProposito.Should().Be("Otro nombre", "barrera: se guardó la edición");
        comando.CambiarUrlAcceso.Should().Be(cambia);
        comando.UrlAcceso.Should().Be(enviada);
    }

    [Theory]
    [InlineData(null, true, true, null)]
    [InlineData("   ", true, true, null)]
    [InlineData(Otra, true, true, Otra)]
    [InlineData("", false, false, null)]
    [InlineData("   ", false, false, null)]
    public async Task Con_la_direccion_oculta_el_vacio_la_conserva_y_la_casilla_la_quita(
        string? escrita, bool quitar, bool cambia, string? enviada)
    {
        var (cut, mediador) = await AbrirEdicionAsync(null, oculta: true);

        if (escrita is not null)
            await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = escrita });
        if (quitar)
            await MarcarQuitarAsync(cut);
        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        var comando = mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle().Subject;
        comando.CambiarUrlAcceso.Should().Be(cambia);
        comando.UrlAcceso.Should().Be(enviada);
    }

    private static async Task EscribirDireccionAsync(IRenderedComponent<CentroWorkspacePanel> cut, string valor)
    {
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = valor });
        await Control(cut, "URL de acceso").BlurAsync(new FocusEventArgs());
    }

    /// <summary>Como quien edita: abre el selector, busca por el nombre y pulsa una de las opciones que pinta.</summary>
    private static async Task ElegirPlataformaAsync(IRenderedComponent<CentroWorkspacePanel> cut, string nombre)
    {
        await Control(cut, "Plataforma").FocusAsync(new FocusEventArgs());
        await Control(cut, "Plataforma").InputAsync(new ChangeEventArgs { Value = nombre });
        await cut.FindAll("[role=option]").Single(o => o.TextContent.Trim() == nombre).ClickAsync(new MouseEventArgs());
    }

    private static ProveedorPlataformaCaeCandidatoDto Candidata(string nombre = "Reconocida") => new(Guid.NewGuid(), nombre, true);

    private static TaskCompletionSource<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>> Pendiente() => new();

    private static DrawerFormulario DrawerDeEdicion(IRenderedComponent<CentroWorkspacePanel> cut) =>
        cut.FindComponents<DrawerFormulario>().Single(d => d.Instance.Titulo == "Editar acceso de gestión documental").Instance;

    [Theory]
    // Salir del campo ya pidió la identificación y «Guardar» llega antes de la respuesta.
    [InlineData(true, 1)]
    [InlineData(true, 0)]
    [InlineData(true, 2)]
    // «Guardar» sin haber salido del campo: identifica antes de guardar.
    [InlineData(false, 1)]
    public async Task Guardar_espera_a_la_plataforma_de_la_direccion_escrita(bool salioDelCampo, int candidatas)
    {
        var respuesta = Pendiente();
        var (cut, mediador) = await AbrirEdicionAsync(null, oculta: true);
        _resolucion.PorUrl = respuesta.Task;
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra });
        var salida = salioDelCampo ? Control(cut, "URL de acceso").BlurAsync(new FocusEventArgs()) : Task.CompletedTask;

        var guardado = Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());
        mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().BeEmpty("la dirección aún no tiene plataforma");

        IReadOnlyList<ProveedorPlataformaCaeCandidatoDto> resultado = [.. Enumerable.Range(1, candidatas).Select(n => Candidata($"Otra {n}"))];
        respuesta.SetResult(resultado);
        await Task.WhenAll(salida, guardado).WaitAsync(TimeSpan.FromSeconds(10));

        var comando = mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle().Subject;
        comando.UrlAcceso.Should().Be(Otra);
        // Sin una sola candidata no va plataforma: el guardado la exige, y nunca es la de la dirección anterior.
        comando.ProveedorPlataformaCaeId.Should().Be(candidatas == 1 ? resultado[0].Id : null);
        _resolucion.Consultas.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Guardar_con_la_identificacion_fallando_no_manda_la_plataforma_anterior(bool salioDelCampo)
    {
        var respuesta = Pendiente();
        var (cut, mediador) = await AbrirEdicionAsync(null, oculta: true);
        _resolucion.PorUrl = respuesta.Task;
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra });
        var salida = salioDelCampo ? Control(cut, "URL de acceso").BlurAsync(new FocusEventArgs()) : Task.CompletedTask;
        var guardado = Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        respuesta.SetException(new InvalidOperationException("Falla la identificación."));
        await Task.WhenAll(salida, guardado).WaitAsync(TimeSpan.FromSeconds(10));

        mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle()
            .Which.ProveedorPlataformaCaeId.Should().BeNull();
        _resolucion.Consultas.Should().ContainSingle();
    }

    private static IReadOnlyList<IElement> CamposDelCanal(IRenderedComponent<CentroWorkspacePanel> cut) =>
        cut.FindComponents<DrawerFormulario>().Single(d => d.Instance.Titulo.EndsWith("acceso de gestión documental"))
            .FindAll(".formulario-drawer-contenido :is(input, select, textarea, .boton)");

    /// <summary>Lo guardado es lo que había a la vista al pulsar «Guardar», también si se escribe durante la espera.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mientras_se_guarda_no_se_puede_escribir_y_tras_un_rechazo_sigue_lo_que_se_guardo(bool enviado)
    {
        var identificacion = Pendiente();
        var respuesta = new TaskCompletionSource<Result>();
        var (cut, mediador) = await AbrirEdicionAsync(Guardada, oculta: false);
        mediador.RespuestaAlEditar = respuesta.Task;
        _resolucion.PorUrl = identificacion.Task;
        await cut.Find(CasillaCredenciales).ChangeAsync(new ChangeEventArgs { Value = true });
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra });
        var salida = Control(cut, "URL de acceso").BlurAsync(new FocusEventArgs());
        var guardado = Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());
        var reconocida = Candidata();
        if (enviado)
        {
            identificacion.SetResult([reconocida]);
            cut.WaitForAssertion(() => mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle());
        }

        cut.WaitForAssertion(() => CamposDelCanal(cut).Should().HaveCountGreaterThan(4).And.OnlyContain(c => c.HasAttribute("disabled")));
        await EscribirDireccionAsync(cut, "");
        await Control(cut, "Notas").InputAsync(new ChangeEventArgs { Value = "Tarde" });
        await cut.Find(CasillaCredenciales).ChangeAsync(new ChangeEventArgs { Value = false });
        if (!enviado)
            identificacion.SetResult([reconocida]);
        respuesta.SetResult(Result.Fallo(Error.Crear("Canal.Prueba", "Rechazo")));
        await Task.WhenAll(salida, guardado).WaitAsync(TimeSpan.FromSeconds(10));

        var comando = mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle().Subject;
        comando.UrlAcceso.Should().Be(Otra);
        comando.ProveedorPlataformaCaeId.Should().Be(reconocida.Id);
        comando.Notas.Should().BeNull();
        comando.CambiarCredenciales.Should().BeTrue();
        cut.Find(CasillaCredenciales).HasAttribute("checked").Should().BeTrue();
        CamposDelCanal(cut).Should().OnlyContain(c => !c.HasAttribute("disabled"));
        Control(cut, "URL de acceso").GetAttribute("value").Should().Be(Otra);
        _resolucion.Consultas.Should().ContainSingle();
    }

    /// <summary>El navegador puede enviar la marca antes de recibir el bloqueo: guardada, borraría credenciales o dirección.</summary>
    [Fact]
    public async Task Una_casilla_marcada_tras_pulsar_guardar_no_borra_nada()
    {
        var identificacion = Pendiente();
        var (cut, mediador) = await AbrirEdicionAsync(null, oculta: true);
        _resolucion.PorUrl = identificacion.Task;
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra });
        var salida = Control(cut, "URL de acceso").BlurAsync(new FocusEventArgs());
        // Vaciar el campo deja en curso la consulta, y «Guardar» la espera.
        await EscribirDireccionAsync(cut, "");
        var guardado = Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());
        mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().BeEmpty("barrera: el guardado espera");

        await cut.Find(CasillaCredenciales).ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.Find(CasillaQuitar).ChangeAsync(new ChangeEventArgs { Value = true });
        identificacion.SetResult([]);
        await Task.WhenAll(salida, guardado).WaitAsync(TimeSpan.FromSeconds(10));

        var comando = mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle().Subject;
        comando.CambiarCredenciales.Should().BeFalse();
        comando.CambiarUrlAcceso.Should().BeFalse();
    }

    [Fact]
    public async Task Una_plataforma_elegida_tras_pulsar_guardar_no_se_guarda()
    {
        var identificacion = Pendiente();
        var (cut, mediador) = await AbrirEdicionAsync(Guardada, oculta: false);
        await Boton(cut, "¿No es correcta? Elegir manualmente").ClickAsync(new MouseEventArgs());
        var elegir = cut.FindComponents<SelectorEntidad>().Single(s => s.Instance.Etiqueta == "Plataforma").Instance.ValorChanged;
        _resolucion.PorUrl = identificacion.Task;
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra });
        var guardado = Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        await cut.InvokeAsync(() => elegir.InvokeAsync(Catalogo[0].Id.ToString()));
        var reconocida = Candidata();
        identificacion.SetResult([reconocida]);
        await guardado.WaitAsync(TimeSpan.FromSeconds(10));

        mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle()
            .Which.ProveedorPlataformaCaeId.Should().Be(reconocida.Id);
    }

#pragma warning disable BL0006 // El manejador que ya tenía el navegador: bUnit no deja usar el de un pintado anterior.
    private static EventCallback ManejadorDeCasilla(IRenderedComponent<CentroWorkspacePanel> cut, string atributo)
    {
        var contenido = new RenderTreeBuilder();
        cut.FindComponents<DrawerFormulario>().Single(d => d.Instance.Titulo.EndsWith("acceso de gestión documental"))
            .Instance.ChildContent!(contenido);
        var marcos = contenido.GetFrames();
        return (EventCallback)marcos.Array.Take(marcos.Count)
            .SkipWhile(m => m.FrameType != RenderTreeFrameType.Attribute || m.AttributeName != atributo)
            .First(m => m.FrameType == RenderTreeFrameType.Attribute && m.AttributeName == "onchange").AttributeValue;
    }
#pragma warning restore BL0006

    /// <summary>Enviados antes de recibir el bloqueo, llegan cuando el guardado ya se rechazó: el siguiente no los lleva.</summary>
    [Fact]
    public async Task Un_cambio_que_llega_tras_el_rechazo_no_va_en_el_siguiente_guardado()
    {
        var respuesta = new TaskCompletionSource<Result>();
        var (cut, mediador) = await AbrirEdicionAsync(null, oculta: true);
        mediador.RespuestaAlEditar = respuesta.Task;
        await Boton(cut, "¿No es correcta? Elegir manualmente").ClickAsync(new MouseEventArgs());
        var credenciales = ManejadorDeCasilla(cut, "data-cambiar-credenciales");
        var quitar = ManejadorDeCasilla(cut, "data-quitar-direccion");
        var elegir = cut.FindComponents<SelectorEntidad>().Single(s => s.Instance.Etiqueta == "Plataforma").Instance.ValorChanged;
        var guardado = Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle("barrera: el guardado se envió"));
        respuesta.SetResult(Result.Fallo(Error.Crear("Canal.Prueba", "Rechazo")));
        await guardado.WaitAsync(TimeSpan.FromSeconds(10));

        await cut.InvokeAsync(() => credenciales.InvokeAsync(new ChangeEventArgs { Value = true }));
        await cut.InvokeAsync(() => quitar.InvokeAsync(new ChangeEventArgs { Value = true }));
        await cut.InvokeAsync(() => elegir.InvokeAsync(Catalogo[0].Id.ToString()));
        Control(cut, "Plataforma").GetAttribute("value").Should().Be("Portal");
        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        var comando = mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().HaveCount(2).And.Subject.Last();
        comando.CambiarCredenciales.Should().BeFalse();
        comando.CambiarUrlAcceso.Should().BeFalse();
        comando.ProveedorPlataformaCaeId.Should().Be(_plataformaGuardada);

        await cut.InvokeAsync(() => ManejadorDeCasilla(cut, "data-cambiar-credenciales").InvokeAsync(new ChangeEventArgs { Value = true }));
        cut.WaitForAssertion(() => cut.Find(CasillaCredenciales).HasAttribute("checked").Should().BeTrue("la marca de ahora sí vale"));
    }

    /// <summary>Dos pulsaciones enviadas antes del bloqueo: una llega durante el guardado y la otra, tras el rechazo.</summary>
    [Fact]
    public async Task Una_pulsacion_que_llega_tras_el_rechazo_no_se_guarda_sin_verse()
    {
        var respuesta = new TaskCompletionSource<Result>();
        var (cut, mediador) = await AbrirEdicionAsync(null, oculta: true);
        mediador.RespuestaAlEditar = respuesta.Task;
        await Control(cut, "Notas").InputAsync(new ChangeEventArgs { Value = "AB" });
        // El navegador conserva el manejador del campo que tenía delante, aunque ya se haya sustituido por otro.
        var campo = cut.FindComponents<CampoTextarea>().Single(c => c.Instance.Etiqueta == "Notas").Instance;
        var manejador = typeof(CampoTextarea).GetMethod("ManejarCambioAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Task EscribirAsync(string texto) =>
            cut.InvokeAsync(() => (Task)manejador.Invoke(campo, [new ChangeEventArgs { Value = texto }])!);
        var guardado = Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle("barrera: el guardado se envió"));

        await EscribirAsync("A");
        respuesta.SetResult(Result.Fallo(Error.Crear("Canal.Prueba", "Rechazo")));
        await guardado.WaitAsync(TimeSpan.FromSeconds(10));
        await EscribirAsync("");

        Control(cut, "Notas").TextContent.Should().Be("AB");
        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());
        mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().HaveCount(2)
            .And.OnlyContain(c => c.Notas == "AB", "es lo que se ve en los dos envíos");
    }

    /// <summary>El catálogo solo trae las activas: la puesta tiene que verse aunque no esté en él.</summary>
    [Theory]
    [InlineData(false, "Portal")]
    [InlineData(true, "Reconocida")]
    public async Task Elegir_a_mano_muestra_la_plataforma_puesta_aunque_no_este_en_el_catalogo(bool otraDireccion, string esperada)
    {
        var (cut, mediador) = await AbrirEdicionAsync(Guardada, oculta: false);
        mediador.RespuestaAlEditar = Task.FromResult(Result.Fallo(Error.Crear("Canal.Prueba", "Rechazo")));
        var reconocida = Candidata();
        if (otraDireccion)
        {
            _resolucion.PorUrl = Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>([Candidata("A"), reconocida]);
            await EscribirDireccionAsync(cut, Otra);
            _resolucion.PorUrl = Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>([reconocida]);
            await EscribirDireccionAsync(cut, Otra + "/2");
        }

        await Boton(cut, "¿No es correcta? Elegir manualmente").ClickAsync(new MouseEventArgs());
        Control(cut, "Plataforma").GetAttribute("value").Should().Be(esperada);
        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle()
            .Which.ProveedorPlataformaCaeId.Should().Be(otraDireccion ? reconocida.Id : _plataformaGuardada);
        Control(cut, "Plataforma").GetAttribute("value").Should().Be(esperada, "tras el rechazo sigue a la vista la que se envió");
    }

    [Theory]
    [InlineData(nameof(TipoCanalGestion.Plataforma))]
    [InlineData(nameof(TipoCanalGestion.Email))]
    public async Task Mientras_se_guarda_un_alta_no_se_puede_escribir(string tipo)
    {
        var respuesta = new TaskCompletionSource<Result<Guid>>();
        var (cut, mediador) = Pintar(null, oculta: true);
        mediador.RespuestaAlCrear = respuesta.Task;
        await Boton(cut, "Añadir acceso").ClickAsync(new MouseEventArgs());
        await Control(cut, "Tipo de canal").ChangeAsync(new ChangeEventArgs { Value = tipo });
        var guardado = Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<CrearCanalGestionCommand>().Should().ContainSingle("barrera: el guardado se envió"));

        cut.WaitForAssertion(() => CamposDelCanal(cut).Should().HaveCountGreaterThan(4).And.OnlyContain(c => c.HasAttribute("disabled")));
        string[] Creados() => [.. CamposDelCanal(cut).Select(c => c.Id).OfType<string>().Where(id => id.Length > 0)];
        var antes = Creados();
        antes.Should().HaveCountGreaterThan(4);
        var cambiarTipo = cut.FindComponents<CampoSelect>().Single(s => s.Instance.Etiqueta == "Tipo de canal").Instance.ValorChanged;
        var otroTipo = tipo == nameof(TipoCanalGestion.Email) ? nameof(TipoCanalGestion.Plataforma) : nameof(TipoCanalGestion.Email);
        await cut.InvokeAsync(() => cambiarTipo.InvokeAsync(otroTipo));

        respuesta.SetResult(Result.Fallo<Guid>(Error.Crear("Canal.Prueba", "Rechazo")));
        await guardado.WaitAsync(TimeSpan.FromSeconds(10));
        await cut.InvokeAsync(() => cambiarTipo.InvokeAsync(otroTipo));

        Creados().Should().HaveSameCount(antes).And.NotIntersectWith(antes, "creados de nuevo, muestran lo que se guardó");
        Control(cut, "Tipo de canal").GetAttribute("value").Should().Be(tipo);
    }

    /// <summary>El segundo guardado espera a que acabe la consulta del formulario cerrado: comparten el contexto de datos.</summary>
    [Fact]
    public async Task Cerrar_mientras_se_identifica_libera_guardar_y_el_siguiente_espera_a_que_acabe_la_consulta()
    {
        var respuesta = Pendiente();
        var (cut, mediador) = await AbrirEdicionAsync(null, oculta: true);
        _resolucion.PorUrl = respuesta.Task;
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra });
        var guardado = Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => DrawerDeEdicion(cut).Guardando.Should().BeTrue("barrera: el guardado espera"));

        await cut.InvokeAsync(() => DrawerDeEdicion(cut).VisibleChanged.InvokeAsync(false));
        await guardado.WaitAsync(TimeSpan.FromSeconds(10));
        await Boton(cut, "Editar").ClickAsync(new MouseEventArgs());
        DrawerDeEdicion(cut).Guardando.Should().BeFalse();
        // Vaciar el campo acaba al momento: solo queda en curso la consulta del formulario cerrado.
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra });
        var descartada = Control(cut, "URL de acceso").BlurAsync(new FocusEventArgs());
        await EscribirDireccionAsync(cut, "");

        var segundo = cut.InvokeAsync(() => DrawerDeEdicion(cut).OnGuardar.InvokeAsync());
        mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().BeEmpty("la consulta anterior sigue en curso");
        respuesta.SetResult([Candidata()]);
        await Task.WhenAll(segundo, descartada).WaitAsync(TimeSpan.FromSeconds(10));

        mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle()
            .Which.ProveedorPlataformaCaeId.Should().Be(_plataformaGuardada, "lo identificado era del formulario cerrado");
    }

    [Fact]
    public async Task En_el_formulario_siguiente_se_escribe_pero_no_se_identifica_hasta_que_acaba_el_guardado_del_cerrado()
    {
        var respuesta = new TaskCompletionSource<Result>();
        var (cut, mediador) = await AbrirEdicionAsync(Guardada, oculta: false);
        mediador.RespuestaAlEditar = respuesta.Task;
        var guardado = Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle("barrera: el guardado se envió"));
        await cut.InvokeAsync(() => DrawerDeEdicion(cut).VisibleChanged.InvokeAsync(false));
        await Boton(cut, "Editar").ClickAsync(new MouseEventArgs());
        CamposDelCanal(cut).Should().OnlyContain(c => !c.HasAttribute("disabled"));
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra });
        var salida = Control(cut, "URL de acceso").BlurAsync(new FocusEventArgs());

        _resolucion.Consultas.Should().BeEmpty("el guardado usa el contexto de datos");
        respuesta.SetResult(Result.Fallo(Error.Crear("Canal.Prueba", "Rechazo")));
        await Task.WhenAll(guardado, salida).WaitAsync(TimeSpan.FromSeconds(10));

        _resolucion.Consultas.Should().ContainSingle();
    }

    /// <summary>Ir a configurar el segundo factor sale de la página sin avisar: con otro formulario abierto, perdería lo escrito en él.</summary>
    [Fact]
    public async Task Pedir_el_segundo_factor_tras_cerrar_el_formulario_no_saca_del_siguiente()
    {
        var respuesta = new TaskCompletionSource<Result>();
        var (cut, mediador) = await AbrirEdicionAsync(Guardada, oculta: false);
        mediador.RespuestaAlEditar = respuesta.Task;
        var direccion = Services.GetRequiredService<NavigationManager>().Uri;
        var guardado = Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());
        await cut.InvokeAsync(() => DrawerDeEdicion(cut).VisibleChanged.InvokeAsync(false));
        await Boton(cut, "Editar").ClickAsync(new MouseEventArgs());

        respuesta.SetException(new SegundoFactorRequeridoParaCredencialesException());
        await guardado.WaitAsync(TimeSpan.FromSeconds(10));

        Services.GetRequiredService<NavigationManager>().Uri.Should().Be(direccion);
        DrawerDeEdicion(cut).Visible.Should().BeTrue();
        DrawerDeEdicion(cut).MensajeError.Should().BeNull();
        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle()
            .Which.Mensaje.Should().StartWith("No se guardó el acceso.");
    }

    /// <summary>El alta admite un acceso sin dirección, pero no sin plataforma.</summary>
    [Theory]
    // Sin llegar a escribir ninguna dirección.
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task En_el_alta_sin_direccion_se_puede_elegir_la_plataforma(int? candidatas)
    {
        var (cut, mediador) = Pintar(null, oculta: true);
        await Boton(cut, "Añadir acceso").ClickAsync(new MouseEventArgs());
        _resolucion.PorUrl = Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>(candidatas == 0 ? [] : [Candidata()]);
        if (candidatas is not null)
        {
            await EscribirDireccionAsync(cut, Otra);
            await EscribirDireccionAsync(cut, "");
        }

        await ElegirPlataformaAsync(cut, "Del catálogo");
        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<CrearCanalGestionCommand>().Should().ContainSingle()
            .Which.ProveedorPlataformaCaeId.Should().Be(Catalogo[0].Id);
    }

    [Fact]
    public async Task Volver_a_una_direccion_con_varias_candidatas_ofrece_solo_esas_y_vaciarla_todo_el_catalogo()
    {
        _resolucion.PorUrl = Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>([Candidata("B"), Candidata("C")]);
        var (cut, _) = Pintar(Guardada, oculta: false, conPlataforma: false);
        await Boton(cut, "Editar").ClickAsync(new MouseEventArgs());
        IEnumerable<string> Opciones() =>
            cut.FindComponents<SelectorEntidad>().Single(s => s.Instance.Etiqueta == "Plataforma").Instance.Opciones.Select(o => o.Texto);
        _resolucion.PorUrl = Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>([]);
        await EscribirDireccionAsync(cut, Otra);
        Opciones().Should().Equal(["Del catálogo"], "barrera: la otra dirección no coincide con ninguna");

        await EscribirDireccionAsync(cut, Guardada);
        Opciones().Should().Equal("B", "C");

        await EscribirDireccionAsync(cut, "");
        Opciones().Should().Equal("Del catálogo");
    }

    [Fact]
    public async Task El_alta_va_al_centro_en_el_que_se_abrio()
    {
        var (cut, mediador) = Pintar(null, oculta: true);
        var centro = cut.Instance.EntidadId;
        await Boton(cut, "Añadir acceso").ClickAsync(new MouseEventArgs());
        await EscribirDireccionAsync(cut, Otra);
        cut.Render(p => p.Add(c => c.EntidadId, Guid.NewGuid()));

        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<CrearCanalGestionCommand>().Should().ContainSingle().Which.CentroId.Should().Be(centro);
    }

    /// <summary>La respuesta de un guardado llega con su formulario cerrado y otro abierto: ese otro no se cierra ni enseña su error.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_respuesta_de_un_formulario_cerrado_no_toca_el_siguiente(bool falla)
    {
        var respuesta = new TaskCompletionSource<Result>();
        var (cut, mediador) = await AbrirEdicionAsync(Guardada, oculta: false);
        mediador.RespuestaAlEditar = respuesta.Task;
        var guardado = Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle("barrera: el guardado se envió"));
        await cut.InvokeAsync(() => DrawerDeEdicion(cut).VisibleChanged.InvokeAsync(false));
        await Boton(cut, "Editar").ClickAsync(new MouseEventArgs());

        respuesta.SetResult(falla ? Result.Fallo(Error.Crear("Canal.Prueba", "Rechazo del primero")) : Result.Exito());
        await guardado.WaitAsync(TimeSpan.FromSeconds(10));

        DrawerDeEdicion(cut).Visible.Should().BeTrue();
        DrawerDeEdicion(cut).MensajeError.Should().BeNull();
        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle()
            .Which.Mensaje.Should().Be(falla ? "Rechazo del primero" : "Acceso de gestión documental guardado.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cerrar_mientras_guardar_espera_no_guarda(bool elPanel)
    {
        var respuesta = Pendiente();
        var (cut, mediador) = await AbrirEdicionAsync(null, oculta: true);
        _resolucion.PorUrl = respuesta.Task;
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra });
        var salida = Control(cut, "URL de acceso").BlurAsync(new FocusEventArgs());
        var guardado = Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        if (elPanel)
            await cut.InvokeAsync(cut.Instance.Dispose);
        else
            await cut.InvokeAsync(() => DrawerDeEdicion(cut).VisibleChanged.InvokeAsync(false));
        respuesta.SetResult([Candidata()]);
        await Task.WhenAll(salida, guardado).WaitAsync(TimeSpan.FromSeconds(10));

        mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Guardar_mientras_se_identifica_al_abrir_usa_esa_plataforma()
    {
        var respuesta = Pendiente();
        _resolucion.PorUrl = respuesta.Task;
        var (cut, mediador) = Pintar(Guardada, oculta: false, conPlataforma: false);
        var apertura = Boton(cut, "Editar").ClickAsync(new MouseEventArgs());
        var guardado = Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());
        var reconocida = Candidata();

        respuesta.SetResult([reconocida]);
        await Task.WhenAll(apertura, guardado).WaitAsync(TimeSpan.FromSeconds(10));

        mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle()
            .Which.ProveedorPlataformaCaeId.Should().Be(reconocida.Id);
    }

    [Fact]
    public async Task El_alta_espera_la_plataforma_y_va_al_centro_en_el_que_se_pulso_guardar()
    {
        var respuesta = Pendiente();
        var (cut, mediador) = Pintar(null, oculta: true);
        var centro = cut.Instance.EntidadId;
        await Boton(cut, "Añadir acceso").ClickAsync(new MouseEventArgs());
        _resolucion.PorUrl = respuesta.Task;
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra });
        var guardado = Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());
        cut.Render(p => p.Add(c => c.EntidadId, Guid.NewGuid()));
        var reconocida = Candidata();

        respuesta.SetResult([reconocida]);
        await guardado.WaitAsync(TimeSpan.FromSeconds(10));

        var comando = mediador.Enviadas.OfType<CrearCanalGestionCommand>().Should().ContainSingle().Subject;
        comando.ProveedorPlataformaCaeId.Should().Be(reconocida.Id);
        comando.CentroId.Should().Be(centro);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(0)]
    public async Task Con_una_sola_candidata_elegir_a_mano_vuelve_a_ofrecer_el_catalogo(int antes)
    {
        var (cut, mediador) = await AbrirEdicionAsync(null, oculta: true);
        _resolucion.PorUrl = Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>(
            [.. Enumerable.Range(1, antes).Select(n => Candidata($"Otra {n}"))]);
        await EscribirDireccionAsync(cut, Otra);
        _resolucion.PorUrl = Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>([Candidata()]);
        await EscribirDireccionAsync(cut, Otra + "/2");

        await Boton(cut, "¿No es correcta? Elegir manualmente").ClickAsync(new MouseEventArgs());
        await ElegirPlataformaAsync(cut, "Del catálogo");
        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle()
            .Which.ProveedorPlataformaCaeId.Should().Be(Catalogo[0].Id);
    }

    [Theory]
    // Acceso con plataforma y dirección a la vista.
    [InlineData(Guardada, true)]
    // Alta: la dirección del principio es la vacía.
    [InlineData("", false)]
    public async Task Volver_a_escribir_la_direccion_del_principio_no_cuenta_como_cambio(string inicial, bool edicion)
    {
        var (cut, _) = Pintar(Guardada, oculta: false);
        await Boton(cut, edicion ? "Editar" : "Añadir acceso").ClickAsync(new MouseEventArgs());
        var drawer = cut.FindComponents<DrawerFormulario>()
            .Single(d => d.Instance.Titulo == (edicion ? "Editar" : "Añadir") + " acceso de gestión documental").Instance;
        _resolucion.PorUrl = Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>([Candidata()]);
        await EscribirDireccionAsync(cut, Otra);
        drawer.HayCambios!().Should().BeTrue("barrera: otra dirección es un cambio");

        await EscribirDireccionAsync(cut, inicial);

        drawer.HayCambios!().Should().BeFalse();
        _resolucion.Consultas.Should().ContainSingle("la del principio ya tiene su plataforma");
    }

    [Theory]
    // La identificación de la apertura llegó a ponerse.
    [InlineData(false)]
    // Se escribió otra dirección antes de que llegara: al volver se pide de nuevo.
    [InlineData(true)]
    public async Task En_un_acceso_sin_plataforma_volver_a_su_direccion_no_cuenta_como_cambio(bool antesDeLaRespuesta)
    {
        var apertura = Pendiente();
        _resolucion.PorUrl = apertura.Task;
        var (cut, _) = Pintar(Guardada, oculta: false, conPlataforma: false);
        var abriendo = Boton(cut, "Editar").ClickAsync(new MouseEventArgs());
        var reconocida = Candidata("De la guardada");
        if (!antesDeLaRespuesta)
            apertura.SetResult([reconocida]);
        _resolucion.PorUrl = Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>([Candidata("De otra")]);
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra });
        var salida = Control(cut, "URL de acceso").BlurAsync(new FocusEventArgs());
        if (antesDeLaRespuesta)
            apertura.SetResult([reconocida]);
        await Task.WhenAll(abriendo, salida).WaitAsync(TimeSpan.FromSeconds(10));
        TextoDe(cut).Should().Contain("Plataforma: De otra", "barrera: la otra dirección cambió la plataforma");

        _resolucion.PorUrl = Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>([reconocida]);
        await EscribirDireccionAsync(cut, Guardada);

        TextoDe(cut).Should().Contain("Plataforma: De la guardada");
        DrawerDeEdicion(cut).HayCambios!().Should().BeFalse();
    }

    /// <summary>La plataforma elegida a mano es de la dirección que había escrita: la del principio recupera la suya.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    // Vaciar antes el campo deja puesta la elegida a mano.
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Volver_a_la_direccion_del_principio_no_le_pone_la_elegida_a_mano_para_otra(bool conPlataforma, bool vaciandoAntes)
    {
        var (cut, mediador) = Pintar(Guardada, oculta: false, conPlataforma);
        await Boton(cut, "Editar").ClickAsync(new MouseEventArgs());
        await EscribirDireccionAsync(cut, Otra);
        await ElegirPlataformaAsync(cut, "Del catálogo");
        if (vaciandoAntes)
            await EscribirDireccionAsync(cut, "");

        await EscribirDireccionAsync(cut, Guardada);
        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        var comando = mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle().Subject;
        comando.CambiarUrlAcceso.Should().BeFalse();
        // Sin plataforma guardada ni reconocida, sigue sin ella: el servidor la pide.
        comando.ProveedorPlataformaCaeId.Should().Be(conPlataforma ? _plataformaGuardada : null);
    }

    [Fact]
    public async Task Volver_a_la_direccion_del_principio_respeta_la_elegida_a_mano_para_ella()
    {
        var (cut, mediador) = await AbrirEdicionAsync(Guardada, oculta: false);
        await Boton(cut, "¿No es correcta? Elegir manualmente").ClickAsync(new MouseEventArgs());
        await ElegirPlataformaAsync(cut, "Del catálogo");
        _resolucion.PorUrl = Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>([Candidata()]);
        await EscribirDireccionAsync(cut, Otra);
        TextoDe(cut).Should().Contain("Plataforma: Reconocida", "barrera: la otra dirección cambió la plataforma");

        await EscribirDireccionAsync(cut, Guardada);
        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle()
            .Which.ProveedorPlataformaCaeId.Should().Be(Catalogo[0].Id);
    }

    /// <summary>Vaciar una dirección a la vista la quita, y con ella la plataforma que puso otra dirección ya descartada.</summary>
    [Fact]
    public async Task Vaciar_una_direccion_a_la_vista_no_guarda_la_plataforma_de_otra_escrita_antes()
    {
        var (cut, mediador) = await AbrirEdicionAsync(Guardada, oculta: false);
        _resolucion.PorUrl = Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>([Candidata()]);
        await EscribirDireccionAsync(cut, Otra);
        await EscribirDireccionAsync(cut, "");

        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        var comando = mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle().Subject;
        comando.UrlAcceso.Should().BeNull();
        comando.ProveedorPlataformaCaeId.Should().Be(_plataformaGuardada);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Descartar_la_direccion_escrita_devuelve_la_plataforma_de_la_guardada(int candidatos)
    {
        var (cut, mediador) = await AbrirEdicionAsync(null, oculta: true);
        _resolucion.PorUrl = Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>(
            [.. Enumerable.Range(1, candidatos).Select(n => new ProveedorPlataformaCaeCandidatoDto(Guid.NewGuid(), $"Otra {n}", true))]);

        await EscribirDireccionAsync(cut, Otra);
        TextoDe(cut).Should().NotContain("Plataforma: Portal", "barrera: la dirección escrita cambió la plataforma");
        await EscribirDireccionAsync(cut, "");

        TextoDe(cut).Should().Contain("Plataforma: Portal");
        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());
        var comando = mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle().Subject;
        comando.CambiarUrlAcceso.Should().BeFalse();
        comando.ProveedorPlataformaCaeId.Should().Be(_plataformaGuardada);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Descartar_la_direccion_escrita_respeta_la_plataforma_elegida_a_mano(bool otraDespues)
    {
        var elegida = Catalogo[0].Id;
        var (cut, mediador) = await AbrirEdicionAsync(null, oculta: true);
        await EscribirDireccionAsync(cut, Otra);
        await ElegirPlataformaAsync(cut, "Del catálogo");
        if (otraDespues)
        {
            _resolucion.PorUrl = Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>(
                [new ProveedorPlataformaCaeCandidatoDto(Guid.NewGuid(), "Reconocida", true)]);
            await EscribirDireccionAsync(cut, Otra + "/2");
            TextoDe(cut).Should().Contain("Plataforma: Reconocida", "barrera: la segunda dirección cambió la plataforma");
        }

        await EscribirDireccionAsync(cut, "");
        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle()
            .Which.ProveedorPlataformaCaeId.Should().Be(elegida);
    }

    [Fact]
    public async Task Una_plataforma_reconocida_tarde_no_se_pone_si_la_direccion_ya_se_descarto()
    {
        var respuesta = new TaskCompletionSource<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>();
        var (cut, mediador) = await AbrirEdicionAsync(null, oculta: true);
        _resolucion.PorUrl = respuesta.Task;
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra });
        var pendiente = Control(cut, "URL de acceso").BlurAsync(new FocusEventArgs());
        await EscribirDireccionAsync(cut, "");

        respuesta.SetResult([new ProveedorPlataformaCaeCandidatoDto(Guid.NewGuid(), "Otra", true)]);
        await pendiente;

        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());
        mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle()
            .Which.ProveedorPlataformaCaeId.Should().Be(_plataformaGuardada);
    }

    [Fact]
    public async Task Una_plataforma_reconocida_para_otra_apertura_no_se_pone_aunque_la_direccion_coincida()
    {
        var respuesta = new TaskCompletionSource<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>();
        var (cut, mediador) = await AbrirEdicionAsync(Guardada, oculta: false);
        _resolucion.PorUrl = respuesta.Task;
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra });
        var pendiente = Control(cut, "URL de acceso").BlurAsync(new FocusEventArgs());
        await Boton(cut, "Editar").ClickAsync(new MouseEventArgs());
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra });

        respuesta.SetResult([new ProveedorPlataformaCaeCandidatoDto(Guid.NewGuid(), "Otra", true)]);
        await pendiente;
        TextoDe(cut).Should().Contain("Plataforma: Portal", "la respuesta de la apertura anterior no se aplica");

        var propia = Candidata("Propia");
        _resolucion.PorUrl = Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>([propia]);
        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());
        var comando = mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle().Subject;
        comando.UrlAcceso.Should().Be(Otra, "barrera: la dirección coincide con la de la apertura anterior");
        comando.ProveedorPlataformaCaeId.Should().Be(propia.Id, "esta apertura identifica su dirección antes de guardar");
    }

    /// <summary>Salir dos veces del campo sin cambiarlo pide una sola identificación, y no puede pisar lo elegido después.</summary>
    [Fact]
    public async Task Una_identificacion_pendiente_no_pisa_la_plataforma_elegida_a_mano()
    {
        var elegida = Catalogo[0].Id;
        var respuesta = new TaskCompletionSource<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>();
        var (cut, mediador) = await AbrirEdicionAsync(null, oculta: true);
        await EscribirDireccionAsync(cut, Otra);
        // La elección que salió del navegador antes de que el aviso sustituyera al selector.
        var elegir = cut.FindComponents<SelectorEntidad>().Single(s => s.Instance.Etiqueta == "Plataforma").Instance.ValorChanged;
        _resolucion.PorUrl = respuesta.Task;
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra + "/2" });
        var primera = Control(cut, "URL de acceso").BlurAsync(new FocusEventArgs());
        var segunda = Control(cut, "URL de acceso").BlurAsync(new FocusEventArgs());
        _resolucion.Consultas.Should().HaveCount(2, "una por dirección");
        _resolucion.Consultas[1].IsCancellationRequested.Should().BeFalse("salir otra vez sin cambiarla no pide otra identificación");
        await cut.InvokeAsync(() => elegir.InvokeAsync(elegida.ToString()));

        respuesta.SetResult([new ProveedorPlataformaCaeCandidatoDto(Guid.NewGuid(), "Reconocida", true)]);
        await Task.WhenAll(primera, segunda);

        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());
        mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle()
            .Which.ProveedorPlataformaCaeId.Should().Be(elegida);
    }

    /// <summary>Las consultas comparten el contexto de datos del circuito, que no admite dos a la vez.</summary>
    [Fact]
    public async Task Dos_identificaciones_van_una_detras_de_otra_y_el_aviso_dura_hasta_la_ultima()
    {
        var primera = new TaskCompletionSource<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>();
        var segunda = new TaskCompletionSource<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>();
        var (cut, _) = await AbrirEdicionAsync(null, oculta: true);
        _resolucion.PorUrl = primera.Task;
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra });
        var primerBlur = Control(cut, "URL de acceso").BlurAsync(new FocusEventArgs());
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra + "/2" });
        var segundoBlur = Control(cut, "URL de acceso").BlurAsync(new FocusEventArgs());
        _resolucion.Consultas.Should().ContainSingle("la segunda espera a que acabe la primera");

        _resolucion.PorUrl = segunda.Task;
        primera.SetResult([new ProveedorPlataformaCaeCandidatoDto(Guid.NewGuid(), "Primera", true)]);
        await primerBlur;
        TextoDe(cut).Should().Contain("Identificando la plataforma");

        segunda.SetResult([new ProveedorPlataformaCaeCandidatoDto(Guid.NewGuid(), "Segunda", true)]);
        await segundoBlur;
        TextoDe(cut).Should().NotContain("Identificando la plataforma").And.Contain("Plataforma: Segunda");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_identificacion_sustituida_que_falla_o_no_acaba_no_estorba_a_la_siguiente(bool falla)
    {
        var primera = new TaskCompletionSource<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>();
        var (cut, _) = await AbrirEdicionAsync(null, oculta: true);
        _resolucion.AtiendeLaCancelacion = !falla;
        _resolucion.PorUrl = primera.Task;
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra });
        var primerBlur = Control(cut, "URL de acceso").BlurAsync(new FocusEventArgs());
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra + "/2" });
        // Antes de salir: al cancelar la primera, la segunda puede consultar enseguida desde otro hilo.
        _resolucion.PorUrl = Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>(
            [new ProveedorPlataformaCaeCandidatoDto(Guid.NewGuid(), "Segunda", true)]);
        var segundoBlur = Control(cut, "URL de acceso").BlurAsync(new FocusEventArgs());

        if (falla)
            primera.SetException(new InvalidOperationException("Falla la que ya no se espera."));
        await Task.WhenAll(primerBlur, segundoBlur).WaitAsync(TimeSpan.FromSeconds(10));

        TextoDe(cut).Should().Contain("Plataforma: Segunda").And.NotContain("Identificando la plataforma");
    }

    /// <summary>Falla mientras se escribe otra dirección, antes de salir del campo; o falla la que sí se espera.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_identificacion_que_falla_no_tumba_el_panel_y_se_puede_repetir(bool escribiendoOtra)
    {
        var consulta = new TaskCompletionSource<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>();
        var (cut, _) = await AbrirEdicionAsync(null, oculta: true);
        _resolucion.PorUrl = consulta.Task;
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra });
        var blur = Control(cut, "URL de acceso").BlurAsync(new FocusEventArgs());
        if (escribiendoOtra)
            await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra + "/2" });

        consulta.SetException(new InvalidOperationException("Falla la identificación."));
        await blur;

        TextoDe(cut).Should().NotContain("Identificando la plataforma");
        TextoDe(cut).Contains("No pudimos identificar esta plataforma").Should().Be(!escribiendoOtra);
        _resolucion.PorUrl = Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>(
            [new ProveedorPlataformaCaeCandidatoDto(Guid.NewGuid(), "Reconocida", true)]);
        await EscribirDireccionAsync(cut, Otra);
        TextoDe(cut).Should().Contain("Plataforma: Reconocida");
    }

    [Fact]
    public async Task Tras_fallar_la_identificacion_salir_del_campo_conserva_la_plataforma_elegida_a_mano()
    {
        var (cut, mediador) = await AbrirEdicionAsync(null, oculta: true);
        _resolucion.PorUrl = Task.FromException<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>(new InvalidOperationException("Falla la identificación."));
        await EscribirDireccionAsync(cut, Otra);
        await ElegirPlataformaAsync(cut, "Del catálogo");
        _resolucion.PorUrl = Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>(
            [new ProveedorPlataformaCaeCandidatoDto(Guid.NewGuid(), "Reconocida", true)]);

        await Control(cut, "URL de acceso").BlurAsync(new FocusEventArgs());
        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle()
            .Which.ProveedorPlataformaCaeId.Should().Be(Catalogo[0].Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Al_cerrar_el_panel_o_el_formulario_no_empieza_la_identificacion_que_esperaba(bool soloElFormulario)
    {
        var primera = new TaskCompletionSource<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>();
        var (cut, _) = await AbrirEdicionAsync(null, oculta: true);
        _resolucion.PorUrl = primera.Task;
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra });
        var primerBlur = Control(cut, "URL de acceso").BlurAsync(new FocusEventArgs());
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra + "/2" });
        var segundoBlur = Control(cut, "URL de acceso").BlurAsync(new FocusEventArgs());

        if (soloElFormulario)
            await cut.InvokeAsync(() => cut.FindComponents<DrawerFormulario>()
                .Single(d => d.Instance.Titulo == "Editar acceso de gestión documental").Instance.VisibleChanged.InvokeAsync(false));
        else
            await cut.InvokeAsync(cut.Instance.Dispose);
        primera.SetResult([]);
        await Task.WhenAll(primerBlur, segundoBlur);

        _resolucion.Consultas.Should().ContainSingle("la segunda esperaba a la primera y ya no hace falta");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Salir_del_campo_sin_cambiar_la_direccion_conserva_la_plataforma(bool elegidaAMano)
    {
        var esperada = _plataformaGuardada;
        var (cut, mediador) = await AbrirEdicionAsync(Guardada, oculta: false);
        if (elegidaAMano)
        {
            esperada = Catalogo[0].Id;
            await EscribirDireccionAsync(cut, Otra);
            await ElegirPlataformaAsync(cut, "Del catálogo");
        }

        _resolucion.PorUrl = Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>(
            [new ProveedorPlataformaCaeCandidatoDto(Guid.NewGuid(), "Reconocida", true)]);
        await Control(cut, "URL de acceso").BlurAsync(new FocusEventArgs());
        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<EditarCanalGestionCommand>().Should().ContainSingle()
            .Which.ProveedorPlataformaCaeId.Should().Be(esperada);
    }

    /// <summary>La respuesta se descartó porque el campo decía otra cosa; volver a escribir la misma dirección la pide de nuevo.</summary>
    [Fact]
    public async Task Volver_a_la_direccion_cuya_respuesta_se_descarto_la_identifica_de_nuevo()
    {
        var primera = new TaskCompletionSource<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>();
        var (cut, _) = await AbrirEdicionAsync(null, oculta: true);
        _resolucion.PorUrl = primera.Task;
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra });
        var primerBlur = Control(cut, "URL de acceso").BlurAsync(new FocusEventArgs());
        await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = Otra + "/2" });
        primera.SetResult([new ProveedorPlataformaCaeCandidatoDto(Guid.NewGuid(), "Reconocida", true)]);
        await primerBlur;
        TextoDe(cut).Should().NotContain("Plataforma: Reconocida", "barrera: la respuesta era de otra dirección");

        await EscribirDireccionAsync(cut, Otra);

        TextoDe(cut).Should().Contain("Plataforma: Reconocida");
    }

    [Fact]
    public async Task Descartar_la_direccion_escrita_deja_elegir_de_todo_el_catalogo()
    {
        var (cut, _) = await AbrirEdicionAsync(null, oculta: true);
        var candidatas = new[] { new ProveedorPlataformaCaeCandidatoDto(Guid.NewGuid(), "B", true), new ProveedorPlataformaCaeCandidatoDto(Guid.NewGuid(), "C", true) };
        _resolucion.PorUrl = Task.FromResult<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>(candidatas);
        await EscribirDireccionAsync(cut, Otra);
        SelectorEntidad Selector() => cut.FindComponents<SelectorEntidad>().Single(s => s.Instance.Etiqueta == "Plataforma").Instance;
        Selector().Opciones.Select(o => o.Texto).Should().Equal(["B", "C"], "barrera: solo salen las candidatas");
        await cut.InvokeAsync(() => Selector().ValorChanged.InvokeAsync(candidatas[0].Id.ToString()));

        await EscribirDireccionAsync(cut, "");

        Selector().Opciones.Select(o => o.Texto).Should().Equal(["Del catálogo", "B"], "la elegida sigue saliendo aunque no esté en el catálogo");
        Selector().Valor.Should().Be(candidatas[0].Id.ToString());
    }

    [Fact]
    public async Task Reabrir_mientras_se_identifica_no_apaga_el_aviso_ni_cuenta_como_cambio()
    {
        var anterior = new TaskCompletionSource<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>();
        var vigente = new TaskCompletionSource<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>();
        _resolucion.PorUrl = anterior.Task;
        var (cut, _) = Pintar(Guardada, oculta: false, conPlataforma: false);
        var primera = Boton(cut, "Editar").ClickAsync(new MouseEventArgs());
        var segunda = Boton(cut, "Editar").ClickAsync(new MouseEventArgs());
        _resolucion.PorUrl = vigente.Task;
        anterior.SetResult([new ProveedorPlataformaCaeCandidatoDto(Guid.NewGuid(), "De la apertura anterior", true)]);
        await primera;
        TextoDe(cut).Should().Contain("Identificando la plataforma").And.NotContain("De la apertura anterior");

        vigente.SetResult([new ProveedorPlataformaCaeCandidatoDto(Guid.NewGuid(), "Reconocida", true)]);
        await segunda;

        TextoDe(cut).Should().Contain("Plataforma: Reconocida").And.NotContain("Identificando la plataforma");
        cut.FindComponents<DrawerFormulario>().Single(d => d.Instance.Titulo == "Editar acceso de gestión documental")
            .Instance.HayCambios!().Should().BeFalse();
    }

    [Fact]
    public async Task Salir_del_campo_sin_tocarlo_mientras_se_identifica_no_cuenta_como_cambio()
    {
        var respuesta = new TaskCompletionSource<IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>>();
        _resolucion.PorUrl = respuesta.Task;
        var (cut, _) = Pintar(Guardada, oculta: false, conPlataforma: false);
        var apertura = Boton(cut, "Editar").ClickAsync(new MouseEventArgs());
        var salida = Control(cut, "URL de acceso").BlurAsync(new FocusEventArgs());

        respuesta.SetResult([new ProveedorPlataformaCaeCandidatoDto(Guid.NewGuid(), "Reconocida", true)]);
        await Task.WhenAll(apertura, salida);

        TextoDe(cut).Should().Contain("Plataforma: Reconocida");
        cut.FindComponents<DrawerFormulario>().Single(d => d.Instance.Titulo == "Editar acceso de gestión documental")
            .Instance.HayCambios!().Should().BeFalse();
    }

    [Fact]
    public async Task La_casilla_de_quitar_solo_sale_con_la_direccion_oculta()
    {
        var (cut, _) = await AbrirEdicionAsync(Guardada, oculta: false);

        cut.FindAll(CasillaQuitar).Should().BeEmpty();
    }

    [Fact]
    public async Task Volver_a_abrir_el_formulario_deja_la_casilla_sin_marcar()
    {
        var (cut, mediador) = await AbrirEdicionAsync(null, oculta: true);
        await MarcarQuitarAsync(cut);
        cut.Find(CasillaQuitar).HasAttribute("checked").Should().BeTrue("barrera: quedó marcada");
        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

        await Boton(cut, "Editar").ClickAsync(new MouseEventArgs());

        cut.Find(CasillaQuitar).HasAttribute("checked").Should().BeFalse();
        await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());
        mediador.Enviadas.OfType<EditarCanalGestionCommand>().Select(c => c.CambiarUrlAcceso).Should().Equal(true, false);
    }

    [Fact]
    public async Task Marcar_quitar_la_direccion_cuenta_como_cambio_sin_guardar()
    {
        var (cut, _) = Pintar(null, oculta: true);
        await Boton(cut, "Editar").ClickAsync(new MouseEventArgs());
        var drawer = cut.FindComponents<DrawerFormulario>()
            .Single(d => d.Instance.Titulo == "Editar acceso de gestión documental");
        drawer.Instance.HayCambios!().Should().BeFalse("barrera: recién abierto no hay nada que perder");

        await MarcarQuitarAsync(cut);

        drawer.Instance.HayCambios!().Should().BeTrue();
    }

    [Fact]
    public void La_ficha_dice_por_que_no_se_muestra_la_direccion()
    {
        var (cut, _) = Pintar(null, oculta: true);

        TextoDe(cut).Should().Contain("Guardada, pero no se muestra porque puede incluir un usuario o una contraseña");
    }

    [Theory]
    [InlineData(false, "es-ES", "La dirección no puede llevar usuario, contraseña ni el signo «@». Escribe las credenciales en sus campos.")]
    [InlineData(true, "es-ES", "La dirección no puede llevar usuario, contraseña ni el signo «@». Escribe las credenciales en sus campos.")]
    [InlineData(false, "ca-ES", "L'adreça no pot portar usuari, contrasenya ni el signe «@». Escriu les credencials als seus camps.")]
    [InlineData(true, "ca-ES", "L'adreça no pot portar usuari, contrasenya ni el signe «@». Escriu les credencials als seus camps.")]
    public async Task El_rechazo_de_una_direccion_con_credenciales_sale_en_el_idioma_de_quien_edita(
        bool alta, string idioma, string esperado)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            var (cut, mediador) = Pintar(null, oculta: true);
            mediador.Rechazo = CredencialesEnUrl.MensajeDeRechazo;
            await Boton(cut, alta ? "Añadir acceso" : "Editar").ClickAsync(new MouseEventArgs());
            await Control(cut, "URL de acceso").InputAsync(new ChangeEventArgs { Value = "https://ana@portal.example.test" });

            await Boton(cut, "Guardar").ClickAsync(new MouseEventArgs());

            mediador.Enviadas.Should().ContainSingle(c => c is EditarCanalGestionCommand || c is CrearCanalGestionCommand);
            TextoDe(cut).Should().Contain(esperado);
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }
}
