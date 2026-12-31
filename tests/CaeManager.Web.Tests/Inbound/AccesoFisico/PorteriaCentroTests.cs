using System.Reflection;
using Bunit;
using CaeManager.Application.Inbound.AccesoFisico.Comprobar;
using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ControlAcceso.Queries.ObtenerMisCentrosDeControlAcceso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.AccesoFisico.Pages;
using CaeManager.Web.Services;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace CaeManager.Web.Tests.Inbound.AccesoFisico;

/// <summary>
/// AF-07 · La portería de un Centro (tarjeta 41), con el patrón de <c>CentroInboundPantallasTests</c>: verde, ámbar y rojo; la
/// proyección de portería sin nada de un requisito que revela salud ni de la proyección completa; el lector USB (campo con foco que
/// comprueba al pulsar Intro); los comandos de registro con el Centro de la ruta; el Centro no asignado; y que la ruta no gana la
/// cámara. La denegación real está en el backend: aquí solo se prueba lo que la página hace con su respuesta.
/// </summary>
public class PorteriaCentroTests : BunitContext
{
    private static readonly Guid CentroId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000041");
    private static readonly Guid OtroCentroId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000042");
    private static readonly Guid TrabajadorId = Guid.Parse("eeeeeeee-0000-0000-0000-000000000041");
    private static readonly Guid ContratoId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000041");
    private static readonly TimeSpan Plazo = TimeSpan.FromSeconds(5);
    private const string CodigoLeido = "TALVEG-QR-PRUEBA-0001";
    private const string Salud = "Reconocimiento médico de aptitud";

    private sealed class MediadorDePrueba : IMediator
    {
        public IReadOnlyList<CentroDeControlAccesoDto> MisCentros { get; set; } = [new(CentroId, "Planta Zaragoza Norte")];
        public Result<ComprobacionCredencialDto> Comprobacion { get; set; } = Result.Exito(Dto(ResultadoComprobacionCredencial.Autorizado));
        public Result<RegistroAccesoDto>? Registro { get; set; }
        public int FallosDeRedPendientes { get; set; }
        public List<object> Peticiones { get; } = [];

        /// <summary>Si se fija, la primera comprobación espera a que el test la suelte: una comprobación en vuelo.</summary>
        public TaskCompletionSource? RetenerPrimeraComprobacion { get; set; }

        /// <summary>Igual, para la primera carga de «Mis Centros».</summary>
        public TaskCompletionSource? RetenerPrimeraCarga { get; set; }

        /// <summary>Igual, para el primer registro de entrada o salida.</summary>
        public TaskCompletionSource? RetenerPrimerRegistro { get; set; }

        /// <summary>
        /// Si se fija, la primera petición que cumpla el predicado lanza un tiempo de espera agotado: una cancelación que no viene
        /// del circuito de la página.
        /// </summary>
        public Func<object, bool>? TiempoDeEsperaEn { get; set; }

        /// <summary>
        /// Retenciones en orden de llegada, para tener varias peticiones del mismo tipo en vuelo (la del Centro anterior y la del
        /// nuevo): cada petición de ese tipo toma la siguiente y espera a que el test la suelte (o la haga fallar con
        /// <see cref="TaskCompletionSource.SetException(Exception)"/>). Sin ninguna en la cola, la petición responde enseguida.
        /// </summary>
        public Queue<TaskCompletionSource> CargasRetenidas { get; } = new();
        public Queue<TaskCompletionSource> ComprobacionesRetenidas { get; } = new();
        public Queue<TaskCompletionSource> RegistrosRetenidos { get; } = new();

        /// <summary>
        /// Si se fija, la primera carga de «Mis Centros» responde con esta lista (tomada al llegar la petición, no al soltarla) y
        /// las siguientes con <see cref="MisCentros"/>: la respuesta tardía del Centro anterior es distinta de la del nuevo.
        /// </summary>
        public IReadOnlyList<CentroDeControlAccesoDto>? MisCentrosDeLaPrimeraCarga { get; set; }

        /// <summary>La respuesta de la comprobación según el Centro de la petición; sin entrada, <see cref="Comprobacion"/>.</summary>
        public Dictionary<Guid, Result<ComprobacionCredencialDto>> ComprobacionEnCentro { get; } = [];

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            Peticiones.Add(request);
            if (TiempoDeEsperaEn is { } agota && agota(request))
            {
                TiempoDeEsperaEn = null;
                throw new TaskCanceledException("tiempo de espera agotado simulado");
            }
            var misCentros = MisCentros;
            if (request is ObtenerMisCentrosDeControlAccesoQuery && MisCentrosDeLaPrimeraCarga is { } primeraLista)
            {
                MisCentrosDeLaPrimeraCarga = null;
                misCentros = primeraLista;
            }
            if (request is ObtenerMisCentrosDeControlAccesoQuery && RetenerPrimeraCarga is { } cargaRetenida)
            {
                RetenerPrimeraCarga = null;
                await cargaRetenida.Task;
            }
            else if (request is ObtenerMisCentrosDeControlAccesoQuery && CargasRetenidas.TryDequeue(out var enColaCarga))
            {
                await enColaCarga.Task;
            }
            if (request is ComprobarCredencialQuery && RetenerPrimeraComprobacion is { } retenida)
            {
                RetenerPrimeraComprobacion = null;
                await retenida.Task;
            }
            else if (request is ComprobarCredencialQuery && ComprobacionesRetenidas.TryDequeue(out var enColaComprobacion))
            {
                await enColaComprobacion.Task;
            }
            if (request is RegistrarEntradaCommand or RegistrarSalidaCommand && RetenerPrimerRegistro is { } registroRetenido)
            {
                RetenerPrimerRegistro = null;
                await registroRetenido.Task;
            }
            else if (request is RegistrarEntradaCommand or RegistrarSalidaCommand && RegistrosRetenidos.TryDequeue(out var enColaRegistro))
            {
                await enColaRegistro.Task;
            }
            if (request is RegistrarEntradaCommand or RegistrarSalidaCommand && FallosDeRedPendientes > 0)
            {
                FallosDeRedPendientes--;
                throw new HttpRequestException("corte de red simulado");
            }

            return (TResponse)(request switch
            {
                ObtenerMisCentrosDeControlAccesoQuery => (object)misCentros,
                ComprobarCredencialQuery q => ComprobacionEnCentro.TryGetValue(q.CentroId, out var enCentro) ? enCentro : Comprobacion,
                RegistrarEntradaCommand => Registro ?? Result.Exito(
                    new RegistroAccesoDto(Guid.NewGuid(), TipoRegistroAcceso.Entrada, VeredictoRegistroAcceso.Autorizado, DateTime.UtcNow, false)),
                RegistrarSalidaCommand => Registro ?? Result.Exito(
                    new RegistroAccesoDto(Guid.NewGuid(), TipoRegistroAcceso.Salida, VeredictoRegistroAcceso.Autorizado, DateTime.UtcNow, false)),
                _ => throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}."),
            });
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }

    private sealed class AntiforgeryFalso : Microsoft.AspNetCore.Components.Forms.AntiforgeryStateProvider
    {
        public override Microsoft.AspNetCore.Components.Forms.AntiforgeryRequestToken? GetAntiforgeryToken() => null;
    }

    private readonly MediadorDePrueba _mediador = new();

    public PorteriaCentroTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        this.ConRolDeEscritura(Roles.ControlAcceso);
        Services.AddScoped<IMediator>(_ => _mediador);
        Services.AddSingleton<Microsoft.AspNetCore.Components.Forms.AntiforgeryStateProvider>(new AntiforgeryFalso());
        Services.AddScoped<CaeManager.Web.Components.DesignSystem.ToastService>();
        Services.AddScoped<CaeManager.Application.Common.ITenantActual>(_ => new SeleccionEmpresaGestionadaDePrueba());
    }

    // Las 07:15 UTC de un día de diciembre son las 8:15 en hora peninsular.
    private static readonly Guid EntradaId = Guid.NewGuid();
    private static readonly DateTime EntroEnUtc = new(2026, 12, 24, 7, 15, 0, DateTimeKind.Utc);

    /// <summary>
    /// La proyección de portería tal como la arma <c>ComprobarCredencialQueryHandler</c> para el rol «Control de acceso». Sin
    /// <paramref name="dentroDesde"/>, sin entrada abierta que la credencial pueda cerrar.
    /// </summary>
    [Fact]
    public async Task Porteria_explica_la_suspension_sin_presentarla_como_un_documento_pendiente()
    {
        _mediador.Comprobacion = Result.Exito(Dto(ResultadoComprobacionCredencial.NoAutorizado)
            with
        { HayContratoSuspendido = true });
        var cut = await AbrirAsync();
        await LeerAsync(cut);
        cut.Find("[data-pieza=porteria-suspension]").TextContent.Should().Contain("contrato suspendido");
        cut.FindAll("[data-pieza=porteria-pendientes]").Should().BeEmpty();
        cut.Find("[data-dato=documento]").TextContent.Should().Be("****678Z");
    }

    private static ComprobacionCredencialDto Dto(
        ResultadoComprobacionCredencial resultado, IReadOnlyList<RequisitoPendienteDto>? pendientes = null,
        Guid? trabajadorId = null, Guid? contratoId = null, DateTime? dentroDesde = null)
    {
        DateOnly? limite = resultado == ResultadoComprobacionCredencial.Autorizado ? new DateOnly(2026, 12, 31) : null;
        return new ComprobacionCredencialDto(resultado, false, "Lucía Ferrer Gil", "****678Z", Guid.NewGuid(), "Montajes Moncayo S.L.",
            limite, pendientes ?? [], trabajadorId, contratoId)
        {
            LimiteContractualDelPase = limite,
            CaducidadQr = new DateOnly(2027, 1, 31),
            DentroDesdeUtc = dentroDesde,
            EntradaAbiertaId = dentroDesde is null ? null : EntradaId
        };
    }

    private static RequisitoPendienteDto Pendiente(string nombre, EstadoRequisitoPendiente estado, DateOnly? fecha = null) =>
        new(nombre, SujetoDelRequisitoInbound.Trabajador, estado, fecha, false);

    // El requisito de salud con nombre, estado y fecha reales: aunque el backend los mandase, la página no pinta ninguno.
    private static readonly DateOnly VencimientoSalud = new(2026, 9, 15);
    private static readonly RequisitoPendienteDto PendienteDeSaludConDatos =
        new(Salud, SujetoDelRequisitoInbound.Trabajador, EstadoRequisitoPendiente.NoAcreditado, VencimientoSalud, ConsulteACoordinacion: true);

    private async Task<IRenderedComponent<PorteriaCentro>> AbrirAsync(Guid? centroId = null)
    {
        var cut = Render<PorteriaCentro>(p => p.Add(c => c.CentroId, centroId ?? CentroId));
        await cut.WaitForStateAsync(() => !cut.Markup.Contains("esqueleto"), Plazo);
        return cut;
    }

    private static async Task LeerAsync(IRenderedComponent<PorteriaCentro> cut, string codigo = CodigoLeido)
    {
        cut.Find("[data-pieza=porteria-codigo]").Input(codigo);
        await cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=porteria-resultado], .alerta-formulario").Should().NotBeEmpty(), Plazo);
    }

    private List<T> Enviadas<T>() => _mediador.Peticiones.OfType<T>().ToList();

    /// <summary>
    /// Espera a lo que el mediador ha anotado. <c>cut.WaitForAssertion</c> solo vuelve a comprobar cuando hay un repintado, y
    /// <see cref="MediadorDePrueba"/> anota la petición después de su <c>Task.Yield</c>, con el repintado de «en vuelo» ya hecho:
    /// si la petición queda retenida no llega otro. Por eso aquí se sondea. La aserción corre en el Dispatcher, como en bUnit, y
    /// así no lee la lista mientras el mediador escribe en ella.
    /// </summary>
    private async Task EsperarEnviadasAsync(IRenderedComponent<PorteriaCentro> cut, Action asercion)
    {
        var reloj = System.Diagnostics.Stopwatch.StartNew();
        // Como en bUnit, una excepción sin capturar del componente hace fallar la espera aunque la petición ya esté anotada.
        while (!Renderer.UnhandledException.IsCompleted)
        {
            try
            {
                await cut.InvokeAsync(asercion);
                break;
            }
            catch (Exception) when (reloj.Elapsed < Plazo)
            {
                await Task.Delay(10);
            }
        }

        if (Renderer.UnhandledException.IsCompleted)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(await Renderer.UnhandledException);
    }

    [Fact]
    public async Task Verde_sin_entrada_abierta_muestra_puede_entrar_con_los_datos_de_porteria_y_solo_ofrece_la_entrada()
    {
        var cut = await AbrirAsync();
        await LeerAsync(cut);

        var resultado = cut.Find("[data-pieza=porteria-resultado]");
        resultado.GetAttribute("data-estado").Should().Be("verde");
        resultado.ClassList.Should().Contain("porteria-verde");
        resultado.TextContent.Should().Contain("Puede entrar").And.Contain("Lucía Ferrer Gil").And.Contain("****678Z")
            .And.Contain("Montajes Moncayo S.L.");
        cut.FindAll("[data-accion=registrar-entrada]").Should().ContainSingle();
        cut.FindAll("[data-accion=registrar-salida]").Should().BeEmpty("no hay ninguna entrada que cerrar");
        cut.FindAll("[data-dato=dentro-desde]").Should().BeEmpty();
    }

    // Decisión del 2026-12-24: la salida solo se ofrece con una entrada abierta que la credencial puede cerrar, y se dice desde
    // cuándo está dentro. El veredicto no impide salir (D-4). B037 impide registrar otra entrada hasta cerrar la anterior.
    [Theory]
    [InlineData(ResultadoComprobacionCredencial.Autorizado, false, true, "registrar-salida")]
    [InlineData(ResultadoComprobacionCredencial.AutorizadoEnTolerancia, false, true, "registrar-salida")]
    [InlineData(ResultadoComprobacionCredencial.NoAutorizado, false, true, "registrar-salida")]
    [InlineData(ResultadoComprobacionCredencial.NoAutorizado, true, true, "registrar-salida")]
    [InlineData(ResultadoComprobacionCredencial.Autorizado, false, false, "registrar-entrada")]
    [InlineData(ResultadoComprobacionCredencial.AutorizadoEnTolerancia, false, false, "registrar-entrada")]
    [InlineData(ResultadoComprobacionCredencial.NoAutorizado, false, false, "")]
    [InlineData(ResultadoComprobacionCredencial.NoAutorizado, true, false, "")]
    public async Task La_salida_y_la_hora_de_la_entrada_salen_solo_con_una_entrada_abierta_sea_cual_sea_el_veredicto(
        ResultadoComprobacionCredencial veredicto, bool requiereReemision, bool dentro, string acciones)
    {
        _mediador.Comprobacion = Result.Exito(
            Dto(veredicto, dentroDesde: dentro ? EntroEnUtc : null) with { RequiereReemision = requiereReemision });
        var cut = await AbrirAsync();
        await LeerAsync(cut);

        cut.FindAll("[data-pieza=porteria-resultado] .boton-primario").Should().HaveCount(acciones.Length > 0 ? 1 : 0);
        string.Join(",", cut.FindAll("[data-accion^=registrar-]").Select(b => b.GetAttribute("data-accion"))).Should().Be(acciones);
        cut.FindAll("[data-dato=dentro-desde]").Should().HaveCount(dentro ? 1 : 0);
        cut.FindAll("[data-dato=fecha-maxima]").Should().HaveCount(veredicto == ResultadoComprobacionCredencial.Autorizado ? 1 : 0,
            "la fecha del pase es independiente de la hora de entrada y de la caducidad del código");
        cut.FindAll(".porteria-acciones").Should().HaveCount(acciones.Length > 0 ? 1 : 0, "sin botones no se pinta su contenedor");
        cut.Find("[data-pieza=porteria-resultado]").TextContent.Should().NotContain("no está dentro",
            "sin la hora no se asegura nada: la entrada puede ser de una credencial que esta no cierra");
    }

    // Quien está dentro casi siempre sale: con la salida en pantalla es la única acción.
    [Theory]
    [InlineData(ResultadoComprobacionCredencial.Autorizado, true, "registrar-salida:primario")]
    [InlineData(ResultadoComprobacionCredencial.AutorizadoEnTolerancia, true, "registrar-salida:primario")]
    [InlineData(ResultadoComprobacionCredencial.NoAutorizado, true, "registrar-salida:primario")]
    [InlineData(ResultadoComprobacionCredencial.Autorizado, false, "registrar-entrada:primario")]
    public async Task La_accion_principal_es_la_salida_si_hay_entrada_abierta_y_si_no_la_entrada(
        ResultadoComprobacionCredencial veredicto, bool dentro, string esperado)
    {
        _mediador.Comprobacion = Result.Exito(Dto(veredicto, dentroDesde: dentro ? EntroEnUtc : null));
        var cut = await AbrirAsync();
        await LeerAsync(cut);

        cut.FindAll("[data-pieza=porteria-resultado] .boton-primario").Should().ContainSingle();
        string.Join(",", cut.FindAll("[data-accion^=registrar-]").Select(b =>
                $"{b.GetAttribute("data-accion")}:{(b.ClassList.Contains("boton-primario") ? "primario" : "secundario")}"))
            .Should().Be(esperado);
    }

    // La frase que manda a la lista depende solo del Centro: decir otra cosa cuando el titular está dentro revelaría que lo está.
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    public async Task Sin_poder_leer_el_carne_manda_a_la_lista_de_quien_esta_dentro_salvo_en_un_Centro_cerrado(
        bool caducado, bool centroCerrado, bool esperado)
    {
        _mediador.MisCentros = [new(CentroId, "Planta Zaragoza Norte") { SoloSalida = centroCerrado }];
        _mediador.Comprobacion = Result.Exito(caducado ? ComprobacionCredencialDto.Caducado : ComprobacionCredencialDto.NoValida);
        var cut = await AbrirAsync();
        await LeerAsync(cut);

        cut.FindAll("[data-pieza=porteria-aviso-salida-sin-carne]").Should().HaveCount(esperado ? 1 : 0);
        cut.FindAll("[data-accion=ver-quien-esta-dentro]").Select(a => a.GetAttribute("href")).Should()
            .Equal(esperado ? new[] { $"/inbound/porteria/{CentroId}/dentro" } : new string[] { });
    }

    [Theory]
    [InlineData("es-ES", "Ya está dentro desde")]
    [InlineData("ca-ES", "Ja és a dins des de")]
    public async Task En_cada_idioma_dice_desde_cuando_esta_dentro_en_hora_peninsular(string cultura, string rotulo)
    {
        var (anterior, anteriorUi) = (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture);
        try
        {
            var info = System.Globalization.CultureInfo.GetCultureInfo(cultura);
            (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture) = (info, info);
            _mediador.Comprobacion = Result.Exito(Dto(ResultadoComprobacionCredencial.Autorizado, dentroDesde: EntroEnUtc));
            var cut = await AbrirAsync();
            await LeerAsync(cut);

            var dato = cut.Find("[data-dato=dentro-desde]");
            dato.TextContent.Should().Be("24/12/2026 08:15", "la hora es la peninsular, no la UTC, con el formato único en pantalla");
            dato.ParentElement!.QuerySelector("dt")!.TextContent.Should().Be(rotulo);
        }
        finally
        {
            (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture) = (anterior, anteriorUi);
        }
    }

    [Theory]
    [InlineData("es-ES", "Carné caducado", "Pide a tu empresa que descargue uno nuevo.",
        "Si está saliendo, busca su nombre en la lista de quién está dentro.")]
    [InlineData("ca-ES", "Carnet caducat", "Demana a la teva empresa que en descarregui un de nou.",
        "Si està sortint, busca'n el nom a la llista de qui és a dins.")]
    public async Task Un_carne_caducado_sale_en_rojo_con_que_hacer_y_sin_datos_ni_botones(
        string cultura, string veredicto, string descripcion, string siSale)
    {
        var (anterior, anteriorUi) = (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture);
        try
        {
            var info = System.Globalization.CultureInfo.GetCultureInfo(cultura);
            (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture) = (info, info);
            _mediador.Comprobacion = Result.Exito(ComprobacionCredencialDto.Caducado);
            var cut = await AbrirAsync();
            await LeerAsync(cut);

            var resultado = cut.Find("[data-pieza=porteria-resultado]");
            resultado.GetAttribute("data-estado").Should().Be("rojo");
            resultado.QuerySelector("h2")!.TextContent.Trim().Should().Be(veredicto);
            resultado.QuerySelectorAll("p").Select(p => p.TextContent).Should().Equal([descripcion, siSale]);
            cut.FindAll("[data-dato], .porteria-acciones, [data-accion^=registrar-]").Should().BeEmpty();

            foreach (var metodo in new[] { "RegistrarEntradaAsync", "RegistrarSalidaAsync" })
            {
                var manejador = typeof(PorteriaCentro).GetMethod(metodo, BindingFlags.NonPublic | BindingFlags.Instance)!;
                await cut.InvokeAsync(() => (Task)manejador.Invoke(cut.Instance, [ComprobacionVigente(cut)])!);
            }
            Enviadas<RegistrarEntradaCommand>().Should().BeEmpty();
            Enviadas<RegistrarSalidaCommand>().Should().BeEmpty();
        }
        finally
        {
            (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture) = (anterior, anteriorUi);
        }
    }

    [Fact]
    public async Task Tras_registrar_la_salida_y_volver_a_leer_la_credencial_ya_no_se_ofrece()
    {
        _mediador.Comprobacion = Result.Exito(Dto(ResultadoComprobacionCredencial.Autorizado, dentroDesde: EntroEnUtc));
        var cut = await AbrirAsync();
        await LeerAsync(cut);
        cut.Find("[data-accion=registrar-salida]").Click();
        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=porteria-confirmacion]").Should().ContainSingle(), Plazo);

        _mediador.Comprobacion = Result.Exito(Dto(ResultadoComprobacionCredencial.Autorizado));
        await LeerAsync(cut);

        cut.FindAll("[data-accion=registrar-salida], [data-dato=dentro-desde]").Should().BeEmpty();
        cut.FindAll("[data-accion=registrar-entrada]").Should().ContainSingle();
    }

    [Theory]
    [InlineData(ResultadoComprobacionCredencial.Autorizado)]
    [InlineData(ResultadoComprobacionCredencial.NoAutorizado)]
    [InlineData(ResultadoComprobacionCredencial.CredencialNoValida)]
    public async Task Registrar_salida_no_envia_nada_sin_entrada_abierta_aunque_el_clic_llegue_al_manejador(
        ResultadoComprobacionCredencial veredicto)
    {
        _mediador.Comprobacion = Result.Exito(veredicto == ResultadoComprobacionCredencial.CredencialNoValida
            ? ComprobacionCredencialDto.NoValida
            : Dto(veredicto));
        var cut = await AbrirAsync();
        await LeerAsync(cut);

        var manejador = typeof(PorteriaCentro).GetMethod("RegistrarSalidaAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await cut.InvokeAsync(() => (Task)manejador.Invoke(cut.Instance, [ComprobacionVigente(cut)])!);

        Enviadas<RegistrarSalidaCommand>().Should().BeEmpty("la guarda de la salida está también en el manejador");
        cut.FindAll("[data-pieza=porteria-confirmacion]").Should().BeEmpty();
    }

    [Fact]
    public async Task Ambar_muestra_que_puede_entrar_en_tolerancia_con_el_requisito_y_su_estado()
    {
        _mediador.Comprobacion = Result.Exito(Dto(ResultadoComprobacionCredencial.AutorizadoEnTolerancia,
            [Pendiente("Formación en trabajos en altura", EstadoRequisitoPendiente.EnTolerancia, new DateOnly(2026, 11, 20))]));
        var cut = await AbrirAsync();
        await LeerAsync(cut);

        var resultado = cut.Find("[data-pieza=porteria-resultado]");
        resultado.GetAttribute("data-estado").Should().Be("ambar");
        resultado.TextContent.Should().Contain("Puede entrar, con documentación en tolerancia");
        var requisito = cut.Find("[data-pendiente=requisito]").TextContent;
        requisito.Should().Contain("Formación en trabajos en altura").And.Contain("En tolerancia");
        cut.FindAll("[data-accion=registrar-entrada]").Should().ContainSingle();
    }

    [Theory]
    [InlineData("es-ES", ResultadoComprobacionCredencial.Autorizado, true, "Autorizado por este contrato; tiene otro sin completar.")]
    [InlineData("ca-ES", ResultadoComprobacionCredencial.Autorizado, true, "Autoritzat per aquest contracte; en té un altre sense completar.")]
    [InlineData("es-ES", ResultadoComprobacionCredencial.AutorizadoEnTolerancia, true, "Autorizado por este contrato; tiene otro sin completar.")]
    [InlineData("es-ES", ResultadoComprobacionCredencial.Autorizado, false, null)]
    [InlineData("es-ES", ResultadoComprobacionCredencial.NoAutorizado, true, null)]
    public async Task Avisa_de_otro_contrato_sin_completar_solo_a_quien_puede_entrar(
        string cultura, ResultadoComprobacionCredencial resultado, bool otro, string? aviso)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultura);
            _mediador.Comprobacion = Result.Exito(Dto(resultado) with { OtroContratoSinCompletar = otro });
            var cut = await AbrirAsync();
            await LeerAsync(cut);

            cut.FindAll("[data-pieza=porteria-otro-contrato]").Select(p => p.TextContent.Trim())
                .Should().Equal(aviso is null ? [] : [aviso]);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Theory]
    [InlineData("es-ES", "La credencial de acceso ya no permite entrar.")]
    [InlineData("ca-ES", "La credencial d’accés ja no permet entrar.")]
    public async Task Al_cambiar_el_documento_pide_reemitir_el_carne_y_solo_ofrece_la_salida(string cultura, string aviso)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultura);
            _mediador.Comprobacion = Result.Exito(Dto(ResultadoComprobacionCredencial.NoAutorizado, dentroDesde: EntroEnUtc) with { RequiereReemision = true });
            var cut = await AbrirAsync();
            await LeerAsync(cut);

            cut.Find("[data-pieza=porteria-resultado] p").TextContent.Should().Be(aviso);
            cut.FindAll("[data-pieza=porteria-resultado] [role=alert]").Should().BeEmpty();
            cut.FindAll("[data-accion=registrar-entrada]").Should().BeEmpty();
            cut.FindAll("[data-accion=registrar-salida]").Should().ContainSingle();
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Theory]
    [InlineData("es-ES", true, "Pendiente de validar", "Acceso denegado, consulte a coordinación")]
    [InlineData("ca-ES", true, "Pendent de validar", "Accés denegat, consulteu coordinació")]
    [InlineData("es-ES", false, "Pendiente de validar", "Acceso denegado, consulte a coordinación")]
    [InlineData("ca-ES", false, "Pendent de validar", "Accés denegat, consulteu coordinació")]
    public async Task La_validacion_pendiente_muestra_el_requisito_y_su_estado_y_mantiene_la_entrada_denegada(
        string cultura, bool consulteACoordinacion, string estado, string aviso)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultura);
            const string nombre = "Seguro de responsabilidad civil";
            var pendiente = Pendiente(nombre, EstadoRequisitoPendiente.PendienteDeValidar, new DateOnly(2026, 10, 1))
                with
            { ConsulteACoordinacion = consulteACoordinacion };
            _mediador.Comprobacion = Result.Exito(Dto(ResultadoComprobacionCredencial.NoAutorizado,
                [pendiente, PendienteDeSaludConDatos]));
            var cut = await AbrirAsync();
            await LeerAsync(cut);

            var panel = cut.Find("[data-pieza=porteria-resultado]");
            panel.GetAttribute("data-estado").Should().Be("rojo");
            panel.ClassList.Should().Contain("porteria-rojo").And.NotContain("porteria-ambar");
            cut.FindAll("[data-accion=registrar-entrada]").Should().BeEmpty();
            cut.Find("[data-pieza=porteria-pendientes]").TextContent.Should().Contain(estado);
            var linea = cut.Find("[data-pendiente=validacion]");
            linea.ClassList.Should().Contain("porteria-pendiente-validacion");
            linea.Children.Select(hijo => hijo.TextContent.Trim()).Should()
                .Equal(consulteACoordinacion ? new[] { nombre, estado, aviso } : new[] { nombre, estado });
            var texto = string.Join(" ", linea.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            texto.Should().Be(consulteACoordinacion ? $"{nombre} — {estado} — {aviso}" : $"{nombre} — {estado}");
            cut.Find("[data-pendiente=coordinacion]").TextContent.Trim().Should().Be(aviso);
            cut.FindAll(".porteria-pendiente-fecha").Should().BeEmpty();
            cut.Markup.Should().NotContain(Salud);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task La_porteria_nombra_los_dos_requisitos_en_validacion_y_solo_muestra_el_aviso_para_el_de_salud()
    {
        const string formacion = "Formación en trabajos en altura";
        const string seguro = "Seguro de responsabilidad civil";
        _mediador.Comprobacion = Result.Exito(Dto(ResultadoComprobacionCredencial.NoAutorizado,
            [Pendiente(formacion, EstadoRequisitoPendiente.PendienteDeValidar) with { ConsulteACoordinacion = true },
             Pendiente(seguro, EstadoRequisitoPendiente.PendienteDeValidar) with { ConsulteACoordinacion = true },
             PendienteDeSaludConDatos]));
        var cut = await AbrirAsync();
        await LeerAsync(cut);

        cut.FindAll("[data-pendiente=validacion] .porteria-pendiente-nombre")
            .Select(elemento => elemento.TextContent.Trim()).Should().Equal(formacion, seguro);
        cut.Find("[data-pendiente=coordinacion]").TextContent.Trim().Should().Be("Acceso denegado, consulte a coordinación");
        cut.Markup.Should().NotContain(Salud);
    }

    [Fact]
    public async Task Rojo_no_ofrece_la_entrada_y_del_requisito_de_salud_solo_dice_que_consulte_a_coordinacion()
    {
        _mediador.Comprobacion = Result.Exito(Dto(ResultadoComprobacionCredencial.NoAutorizado,
            [Pendiente("Formación en trabajos en altura", EstadoRequisitoPendiente.Vencido, new DateOnly(2026, 10, 1)), PendienteDeSaludConDatos], dentroDesde: EntroEnUtc));
        var cut = await AbrirAsync();
        await LeerAsync(cut);

        var resultado = cut.Find("[data-pieza=porteria-resultado]");
        resultado.GetAttribute("data-estado").Should().Be("rojo");
        resultado.TextContent.Should().Contain("No puede entrar");
        cut.FindAll("[data-accion=registrar-entrada]").Should().BeEmpty("sin autorización no se registra una entrada");
        cut.FindAll("[data-accion=registrar-salida]").Should().ContainSingle("D-4: la salida se admite aunque ya no esté autorizado");

        // El requisito de salud: una línea genérica, sin nombre, estado ni fecha.
        cut.Find("[data-pendiente=coordinacion]").TextContent.Trim().Should().Be("Acceso denegado, consulte a coordinación");
        cut.Find("[data-pendiente=coordinacion]").Children.Should().BeEmpty();
        cut.Markup.Should().NotContain(Salud).And.NotContain("médic");
    }

    [Theory]
    [InlineData(ResultadoComprobacionCredencial.NoAutorizado, "rojo", "Acceso denegado, consulte a coordinación")]
    [InlineData(ResultadoComprobacionCredencial.AutorizadoEnTolerancia, "ambar", "Requisito pendiente, consulte a coordinación")]
    public async Task El_requisito_de_salud_se_rotula_segun_el_veredicto_sin_nombre_estado_ni_fecha(
        ResultadoComprobacionCredencial resultado, string color, string rotulo)
    {
        // D-1: en rojo, el rótulo decidido; en ámbar, otro que no contradiga «Puede entrar». El DTO trae nombre, estado y fecha
        // reales del requisito de salud para que el test mida el filtrado de la página y no lo que ya filtra el backend.
        _mediador.Comprobacion = Result.Exito(Dto(resultado,
            [Pendiente("Formación en trabajos en altura", EstadoRequisitoPendiente.Rechazado, new DateOnly(2026, 10, 1)),
             PendienteDeSaludConDatos]));
        var cut = await AbrirAsync();
        await LeerAsync(cut);

        cut.Find("[data-pieza=porteria-resultado]").GetAttribute("data-estado").Should().Be(color);
        var linea = cut.Find("[data-pendiente=coordinacion]");
        linea.TextContent.Trim().Should().Be(rotulo);
        linea.Children.Should().BeEmpty();
        // El otro requisito sí sale con su estado y su fecha: la ausencia de los del requisito de salud no es porque no se pinten.
        cut.Find("[data-pendiente=requisito]").TextContent.Should().Contain("Rechazado")
            .And.Contain(new DateOnly(2026, 10, 1).ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture));

        var markup = cut.Markup;
        markup.Should().NotContain(Salud).And.NotContain("médic").And.NotContain("No acreditado")
            .And.NotContain(VencimientoSalud.ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture))
            .And.NotContain(VencimientoSalud.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Ningun_estado_ni_resultado_sale_en_crudo_y_nada_de_la_proyeccion_completa_llega_al_DOM()
    {
        // Mide la proyección de portería tal como llega del backend: los Id del sujeto que trae (Trabajador, Contrato) no se pintan,
        // ningún enum sale en crudo y el requisito de salud llega ya sin nombre ni estado. Que llegue así lo fija
        // ComprobarCredencialTests en Application; esta página no recibe la proyección completa (el rol «Control de acceso» no
        // tiene ValidarInbound) y este test no prueba qué haría con ella.
        _mediador.Comprobacion = Result.Exito(Dto(ResultadoComprobacionCredencial.NoAutorizado,
            [Pendiente("Seguro de responsabilidad civil", EstadoRequisitoPendiente.SinDocumentoValidado),
             Pendiente("Formación en trabajos en altura", EstadoRequisitoPendiente.Rechazado),
             Pendiente("Seguro de accidentes", EstadoRequisitoPendiente.PendienteDeSubir),
             Pendiente("Carné de carretillero", EstadoRequisitoPendiente.SinFechaDeVencimiento),
             Pendiente(Salud, EstadoRequisitoPendiente.NoAcreditado) with { Requisito = null, Estado = null, ConsulteACoordinacion = true }],
            trabajadorId: TrabajadorId, contratoId: ContratoId));
        var cut = await AbrirAsync();
        await LeerAsync(cut);

        var markup = cut.Markup;
        markup.Should().Contain("Sin documento validado").And.Contain("Rechazado · sin nueva validación").And.Contain("Sin fecha de vencimiento")
            .And.Contain("Sin nueva documentación validada").And.NotContain("Pendiente de subir");
        // Los nombres de una sola palabra (Rechazado, Vencido, Trabajador…) coinciden con su rótulo: se miran los compuestos.
        var crudos = Enum.GetNames<EstadoRequisitoPendiente>().Concat(Enum.GetNames<ResultadoComprobacionCredencial>())
            .Concat(Enum.GetNames<SujetoDelRequisitoInbound>())
            .Where(n => n.Skip(1).Any(char.IsUpper))
            .ToList();
        crudos.Should().Contain(["SinDocumentoValidado", "NoAutorizado", "CredencialNoValida"]);
        foreach (var crudo in crudos)
            markup.Should().NotContain(crudo, "un enum no se enseña en crudo");
        markup.Should().NotContain(TrabajadorId.ToString()).And.NotContain(ContratoId.ToString()).And.NotContain(CodigoLeido,
            "el token leído no se repinta");
    }

    [Fact]
    public async Task Credencial_no_valida_es_rojo_sin_datos_ni_registro()
    {
        _mediador.Comprobacion = Result.Exito(ComprobacionCredencialDto.NoValida);
        var cut = await AbrirAsync();
        await LeerAsync(cut);

        var resultado = cut.Find("[data-pieza=porteria-resultado]");
        resultado.GetAttribute("data-estado").Should().Be("rojo");
        resultado.TextContent.Should().Contain("Credencial no válida");
        cut.FindAll("[data-dato]").Should().BeEmpty();
        cut.FindAll("[data-accion=registrar-entrada], [data-accion=registrar-salida]").Should().BeEmpty();
        cut.FindAll("[data-pieza=porteria-solo-salida]").Should().BeEmpty();
    }

    // Decisión del 2026-11-25: quien tiene una entrada abierta siempre puede salir, también con la credencial revocada, en
    // estado Caducada, de serie antigua o con el token caducado. La comprobación lo marca con SoloSalida.
    [Fact]
    public async Task Credencial_no_valida_con_entrada_abierta_solo_ofrece_registrar_la_salida()
    {
        _mediador.Comprobacion = Result.Exito(ComprobacionCredencialDto.SoloSalidaDe("Lucía Ferrer Gil", "12345678Z", EntradaId));
        var cut = await AbrirAsync();
        await LeerAsync(cut);

        cut.FindAll("[data-pieza=porteria-resultado] .boton-primario").Should().ContainSingle();
        var resultado = cut.Find("[data-pieza=porteria-resultado]");
        resultado.GetAttribute("data-estado").Should().Be("rojo");
        resultado.TextContent.Should().Contain("Credencial no válida");
        cut.Find("[data-pieza=porteria-solo-salida]").TextContent.Should().Be(
            "Lucía Ferrer Gil tiene una entrada abierta en este Centro. Con esta credencial no puede entrar, pero puedes registrar su salida.");
        resultado.TextContent.Should().NotContain("Vuelve a leerla");
        // Decisión del 2026-12-05, (a): el DNI parcial, como en la comprobación normal, para comprobar que quien sale es el
        // titular de la entrada que se va a cerrar. Solo el nombre y el documento enmascarado; ningún otro dato.
        cut.Find("[data-dato=nombre]").TextContent.Should().Be("Lucía Ferrer Gil");
        cut.Find("[data-dato=documento]").TextContent.Should().Be("****678Z");
        resultado.TextContent.Should().NotContain("12345678Z");
        cut.FindAll("[data-dato]").Select(d => d.GetAttribute("data-dato")).Should().Equal(["nombre", "documento"],
            "ningún otro dato de la credencial");
        cut.FindAll("[data-accion=registrar-entrada]").Should().BeEmpty();

        cut.Find("[data-accion=registrar-salida]").Click();

        cut.WaitForAssertion(() => cut.Find("[data-pieza=porteria-confirmacion]").TextContent
            .Should().Be("Salida de Lucía Ferrer Gil registrada."), Plazo);
        var comando = Enviadas<RegistrarSalidaCommand>().Should().ContainSingle().Which;
        (comando.CentroId, comando.Token, comando.Medio, comando.EntradaId).Should().Be((CentroId, CodigoLeido, MedioRegistroAcceso.PorteriaWeb, EntradaId));
        Enviadas<RegistrarEntradaCommand>().Should().BeEmpty();
        cut.FindAll("[data-pieza=porteria-resultado]").Should().BeEmpty("tras registrar, la pantalla espera la credencial siguiente");
    }

    [Fact]
    public async Task Tras_la_baja_del_Centro_se_rechaza_la_entrada_y_la_porteria_puede_registrar_la_salida_pendiente()
    {
        _mediador.MisCentros = [new(CentroId, "Planta Zaragoza Norte") { SoloSalida = true }];
        var cut = await AbrirAsync();

        _mediador.Comprobacion = Result.Fallo<ComprobacionCredencialDto>(AutorizacionInboundErrores.SinCapacidad);
        await LeerAsync(cut, "sin-entrada-abierta");
        cut.FindAll("[data-accion=registrar-entrada], [data-accion=registrar-salida]").Should().BeEmpty();
        cut.FindAll("[data-pieza=porteria-no-asignado]").Should().BeEmpty();

        _mediador.Comprobacion = Result.Exito(ComprobacionCredencialDto.SoloSalidaDe("Lucía Ferrer Gil", "12345678Z", EntradaId));
        await LeerAsync(cut);
        cut.FindAll("[data-accion=registrar-entrada]").Should().BeEmpty();
        cut.Find("[data-accion=registrar-salida]").Click();

        cut.WaitForAssertion(() => cut.Find("[data-pieza=porteria-confirmacion]").TextContent
            .Should().Be("Salida de Lucía Ferrer Gil registrada."), Plazo);
        var salida = Enviadas<RegistrarSalidaCommand>().Should().ContainSingle().Which;
        (salida.CentroId, salida.Token).Should().Be((CentroId, CodigoLeido));
        Enviadas<RegistrarEntradaCommand>().Should().BeEmpty();
    }

    [Theory]
    [InlineData("es-ES", "Centro cerrado. Solo se pueden registrar las salidas pendientes.")]
    [InlineData("ca-ES", "Centre tancat. Només es poden registrar les sortides pendents.")]
    public async Task Un_Centro_de_baja_con_salidas_pendientes_avisa_de_que_esta_cerrado_en_cada_idioma(string cultura, string aviso)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultura);
            _mediador.MisCentros = [new(CentroId, "Planta Zaragoza Norte") { SoloSalida = true }];
            var cut = await AbrirAsync();

            cut.Find("[role=status] > [data-pieza=porteria-centro-cerrado]").TextContent.Should().Be(aviso);
            cut.Find("[data-pieza=porteria-codigo]").GetAttribute("aria-describedby").Should().Be(
                "porteria-centro-cerrado porteria-codigo-ayuda", "el campo recibe el foco al abrir y tiene que leer el aviso");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task El_aviso_de_Centro_cerrado_no_sale_en_un_Centro_vigente()
    {
        var cut = await AbrirAsync();

        cut.Find("[data-pieza=porteria-codigo]").GetAttribute("aria-describedby").Should().Be("porteria-codigo-ayuda");
        cut.FindAll("[data-pieza=porteria-centro-cerrado]").Should().BeEmpty();
        cut.Find("[data-pieza=porteria-estado-centro]").GetAttribute("role").Should().Be("status", "la región existe antes del aviso");
    }

    // «Solo salida» llega igual con el Centro de baja y con una credencial caducada en un Centro vigente: el aviso sigue al Centro.
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Tras_una_lectura_de_solo_salida_el_aviso_de_Centro_cerrado_sigue_al_estado_actual_del_Centro(
        bool cerradoAlAbrir, bool cerradoAhora)
    {
        _mediador.MisCentrosDeLaPrimeraCarga = [new(CentroId, "Planta Zaragoza Norte") { SoloSalida = cerradoAlAbrir }];
        _mediador.MisCentros = [new(CentroId, "Planta Zaragoza Norte") { SoloSalida = cerradoAhora }];
        _mediador.Comprobacion = Result.Exito(ComprobacionCredencialDto.SoloSalidaDe("Lucía Ferrer Gil", "12345678Z", EntradaId));
        var cut = await AbrirAsync();
        cut.FindAll("[data-pieza=porteria-centro-cerrado]").Should().HaveCount(cerradoAlAbrir ? 1 : 0);

        await LeerAsync(cut);

        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=porteria-centro-cerrado]").Should().HaveCount(cerradoAhora ? 1 : 0), Plazo);
        cut.FindAll("[data-accion=registrar-entrada]").Should().BeEmpty();
        cut.Find("[data-accion=registrar-salida]").Click();
        await EsperarEnviadasAsync(cut, () => Enviadas<RegistrarSalidaCommand>().Should().ContainSingle());
    }

    [Fact]
    public async Task Si_falla_la_relectura_del_Centro_la_salida_se_puede_registrar_igual()
    {
        _mediador.MisCentros = [new(CentroId, "Planta Zaragoza Norte") { SoloSalida = true }];
        _mediador.Comprobacion = Result.Exito(ComprobacionCredencialDto.SoloSalidaDe("Lucía Ferrer Gil", "12345678Z", EntradaId));
        var cut = await AbrirAsync();
        _mediador.TiempoDeEsperaEn = p => p is ObtenerMisCentrosDeControlAccesoQuery;

        await LeerAsync(cut);

        _mediador.TiempoDeEsperaEn.Should().BeNull("control: la relectura se hizo y falló");
        cut.FindAll(".alerta-formulario").Should().BeEmpty();
        cut.FindAll("[data-pieza=porteria-centro-cerrado]").Should().ContainSingle();
        cut.Find("[data-accion=registrar-salida]").Click();
        await EsperarEnviadasAsync(cut, () => Enviadas<RegistrarSalidaCommand>().Should().ContainSingle());
    }

    [Fact]
    public async Task El_aviso_de_Centro_cerrado_desaparece_al_restaurar_el_Centro()
    {
        _mediador.MisCentrosDeLaPrimeraCarga = [new(CentroId, "Planta Zaragoza Norte") { SoloSalida = true }];
        var cut = await AbrirAsync();
        cut.FindAll("[data-pieza=porteria-centro-cerrado]").Should().ContainSingle();

        await LeerAsync(cut);

        cut.Find("[data-pieza=porteria-resultado]").GetAttribute("data-estado").Should().Be("verde");
        Enviadas<ObtenerMisCentrosDeControlAccesoQuery>().Should().HaveCount(2);
        cut.FindAll("[data-pieza=porteria-centro-cerrado]").Should().BeEmpty();
    }

    [Fact]
    public async Task Si_el_Centro_causa_baja_entre_lectura_y_clic_la_entrada_falla_y_el_lector_sigue_disponible_para_salir()
    {
        var cut = await AbrirAsync();
        await LeerAsync(cut);
        _mediador.MisCentros = [new(CentroId, "Planta Zaragoza Norte") { SoloSalida = true }];
        _mediador.Registro = Result.Fallo<RegistroAccesoDto>(AutorizacionInboundErrores.SinCapacidad);
        cut.Find("[data-accion=registrar-entrada]").Click();

        cut.WaitForAssertion(() => cut.FindAll(".alerta-formulario").Should().NotBeEmpty(), Plazo);
        Enviadas<RegistrarEntradaCommand>().Should().ContainSingle();
        cut.FindAll("[data-accion=registrar-entrada], [data-pieza=porteria-confirmacion]").Should().BeEmpty();
        _mediador.Registro = null;
        _mediador.Comprobacion = Result.Exito(ComprobacionCredencialDto.SoloSalidaDe("Lucía Ferrer Gil", "12345678Z", EntradaId));
        await LeerAsync(cut, "con-entrada-abierta");
        cut.Find("[data-accion=registrar-salida]").Click();
        await EsperarEnviadasAsync(cut, () => Enviadas<RegistrarSalidaCommand>().Should().ContainSingle().Which.Token
            .Should().Be("con-entrada-abierta"));
    }

    [Fact]
    public async Task Al_restaurar_el_Centro_la_misma_lectura_permite_registrar_la_entrada_sin_reabrir_la_porteria()
    {
        _mediador.MisCentrosDeLaPrimeraCarga = [new(CentroId, "Planta Zaragoza Norte") { SoloSalida = true }];
        var cut = await AbrirAsync();

        await LeerAsync(cut);
        cut.Find("[data-accion=registrar-entrada]").Click();

        await EsperarEnviadasAsync(cut, () => Enviadas<RegistrarEntradaCommand>().Should().ContainSingle());
        var entrada = Enviadas<RegistrarEntradaCommand>().Single();
        (entrada.CentroId, entrada.Token).Should().Be((CentroId, CodigoLeido));
        Enviadas<ComprobarCredencialQuery>().Should().ContainSingle();
    }

    [Fact]
    public async Task Si_se_restaura_el_Centro_tras_una_denegacion_el_lector_sigue_disponible_sin_recuperar_la_lectura_denegada()
    {
        _mediador.MisCentrosDeLaPrimeraCarga = [new(CentroId, "Planta Zaragoza Norte") { SoloSalida = true }];
        var cut = await AbrirAsync();
        _mediador.Comprobacion = Result.Fallo<ComprobacionCredencialDto>(AutorizacionInboundErrores.SinCapacidad);
        await LeerAsync(cut, "denegada");
        cut.FindAll("[data-accion=registrar-entrada], [data-accion=registrar-salida]").Should().BeEmpty();

        _mediador.Comprobacion = Result.Exito(Dto(ResultadoComprobacionCredencial.Autorizado));
        await LeerAsync(cut);
        cut.Find("[data-accion=registrar-entrada]").Click();
        await EsperarEnviadasAsync(cut, () => Enviadas<RegistrarEntradaCommand>().Should().ContainSingle().Which.Token
            .Should().Be(CodigoLeido));
    }

    [Fact]
    public async Task Una_lectura_discordante_se_descarta_si_el_Centro_ya_no_esta_asignado()
    {
        _mediador.MisCentrosDeLaPrimeraCarga = [new(CentroId, "Planta Zaragoza Norte") { SoloSalida = true }];
        _mediador.MisCentros = [];
        var cut = await AbrirAsync();

        cut.Find("[data-pieza=porteria-codigo]").Input(CodigoLeido);
        await cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });

        cut.FindAll("[data-pieza=porteria-no-asignado]").Should().ContainSingle();
        cut.FindAll("[data-pieza=porteria-resultado], [data-accion=registrar-entrada], [data-accion=registrar-salida]").Should().BeEmpty();
    }

    [Fact]
    public async Task Una_autorizacion_de_entrada_desfasada_no_se_ofrece_en_un_Centro_de_baja()
    {
        _mediador.MisCentros = [new(CentroId, "Planta Zaragoza Norte") { SoloSalida = true }];
        var cut = await AbrirAsync();
        await LeerAsync(cut);

        cut.FindAll("[data-accion=registrar-entrada], [data-pieza=porteria-resultado]").Should().BeEmpty();
        Enviadas<RegistrarEntradaCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task El_lector_USB_escribe_en_el_campo_con_foco_y_al_pulsar_Intro_comprueba_en_el_Centro_de_la_ruta()
    {
        var cut = await AbrirAsync();

        var campo = cut.Find("[data-pieza=porteria-codigo]");
        campo.HasAttribute("autofocus").Should().BeTrue();
        cut.WaitForAssertion(() => JSInterop.VerifyFocusAsyncInvoke(), Plazo);

        campo.Input(CodigoLeido);
        await cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "a" });
        Enviadas<ComprobarCredencialQuery>().Should().BeEmpty("solo Intro envía");

        await cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        await EsperarEnviadasAsync(cut, () => Enviadas<ComprobarCredencialQuery>().Should().ContainSingle()
            .Which.Should().Be(new ComprobarCredencialQuery(CodigoLeido, CentroId)));
        cut.WaitForAssertion(() => cut.Find("[data-pieza=porteria-codigo]").GetAttribute("value").Should().BeEmpty(
            "el campo queda limpio para la credencial siguiente"), Plazo);
    }

    [Fact]
    public async Task El_boton_Comprobar_credencial_comprueba_lo_escrito_a_mano()
    {
        var cut = await AbrirAsync();
        cut.Find("[data-pieza=porteria-codigo]").Input("  " + CodigoLeido + " ");
        cut.Find("[data-accion=comprobar]").Click();

        await EsperarEnviadasAsync(cut, () => Enviadas<ComprobarCredencialQuery>().Should().ContainSingle()
            .Which.Token.Should().Be(CodigoLeido));
    }

    [Fact]
    public async Task Sin_codigo_no_comprueba_y_lo_dice()
    {
        var cut = await AbrirAsync();
        await cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });

        cut.WaitForAssertion(() => cut.Find(".alerta-formulario").TextContent.Should().Contain("Lee una credencial"), Plazo);
        Enviadas<ComprobarCredencialQuery>().Should().BeEmpty();
    }

    [Fact]
    public async Task Registrar_entrada_envia_RegistrarEntradaCommand_con_el_Centro_de_la_ruta_y_el_token_comprobado()
    {
        var cut = await AbrirAsync();
        await LeerAsync(cut);
        cut.Find("[data-accion=registrar-entrada]").Click();

        cut.WaitForAssertion(() => cut.Find("[data-pieza=porteria-confirmacion]").TextContent
            .Should().Be("Entrada de Lucía Ferrer Gil registrada."), Plazo);
        var comando = Enviadas<RegistrarEntradaCommand>().Should().ContainSingle().Which;
        comando.CentroId.Should().Be(CentroId);
        comando.Token.Should().Be(CodigoLeido);
        comando.ClaveIdempotencia.Should().NotBeEmpty();
        comando.Medio.Should().Be(MedioRegistroAcceso.PorteriaWeb);
        comando.FechaDatosInstantaneaUtc.Should().BeNull();
        Enviadas<RegistrarSalidaCommand>().Should().BeEmpty();
        cut.FindAll("[data-pieza=porteria-resultado]").Should().BeEmpty("tras registrar, la pantalla espera la credencial siguiente");
    }

    [Fact]
    public async Task Registrar_salida_envia_RegistrarSalidaCommand_con_el_Centro_de_la_ruta_aunque_no_pueda_entrar()
    {
        _mediador.Comprobacion = Result.Exito(Dto(ResultadoComprobacionCredencial.NoAutorizado, dentroDesde: EntroEnUtc));
        var cut = await AbrirAsync();
        await LeerAsync(cut);
        cut.Find("[data-accion=registrar-salida]").Click();

        cut.WaitForAssertion(() => cut.Find("[data-pieza=porteria-confirmacion]").TextContent
            .Should().Be("Salida de Lucía Ferrer Gil registrada."), Plazo);
        var comando = Enviadas<RegistrarSalidaCommand>().Should().ContainSingle().Which;
        comando.CentroId.Should().Be(CentroId);
        comando.Token.Should().Be(CodigoLeido);
        comando.EntradaId.Should().Be(EntradaId, "se cierra la entrada que se comprobó");
        comando.Medio.Should().Be(MedioRegistroAcceso.PorteriaWeb);
        Enviadas<RegistrarEntradaCommand>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(ResultadoComprobacionCredencial.Autorizado, "RegistrarEntradaAsync")]
    [InlineData(ResultadoComprobacionCredencial.Autorizado, "RegistrarSalidaAsync")]
    [InlineData(ResultadoComprobacionCredencial.NoAutorizado, "RegistrarSalidaAsync")]
    public async Task Con_otro_codigo_escrito_sin_comprobar_no_se_registra_a_la_persona_anterior(
        ResultadoComprobacionCredencial anterior, string manejador)
    {
        _mediador.Comprobacion = Result.Exito(Dto(anterior, dentroDesde: manejador == "RegistrarSalidaAsync" ? EntroEnUtc : null));
        var cut = await AbrirAsync();
        await LeerAsync(cut);

        // El lector que no termina con Intro: el código de la segunda persona se queda en el campo.
        cut.Find("[data-pieza=porteria-codigo]").Input(Siguiente);

        cut.FindAll("[data-pieza=porteria-resultado]").Should().BeEmpty("al leer otro código se retira el veredicto anterior");
        cut.FindAll("[data-pieza=porteria-codigo-sin-comprobar]").Should().ContainSingle();
        cut.FindAll("[data-accion^=registrar-]").Should().BeEmpty();

        // El clic que llega igualmente, antes de que el navegador retire el botón.
        var registrar = typeof(PorteriaCentro).GetMethod(manejador, BindingFlags.NonPublic | BindingFlags.Instance)!;
        await cut.InvokeAsync(() => (Task)registrar.Invoke(cut.Instance, [ComprobacionVigente(cut)])!);
        Enviadas<RegistrarEntradaCommand>().Should().BeEmpty();
        Enviadas<RegistrarSalidaCommand>().Should().BeEmpty();

        _mediador.Comprobacion = Result.Exito(Dto(ResultadoComprobacionCredencial.Autorizado) with { Nombre = "Marcos Gil Soto" });
        await cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        cut.WaitForAssertion(() => cut.Find("[data-dato=nombre]").TextContent.Should().Be("Marcos Gil Soto"), Plazo);
        cut.WaitForAssertion(() => cut.Find("[data-pieza=porteria-resultado]").GetAttribute("data-anterior").Should().Be("no"), Plazo);
        cut.Find("[data-accion=registrar-entrada]").Click();
        await EsperarEnviadasAsync(cut, () => Enviadas<RegistrarEntradaCommand>().Should().ContainSingle().Which.Token.Should().Be(Siguiente));
    }

    private static object ComprobacionVigente(IRenderedComponent<PorteriaCentro> cut) =>
        typeof(PorteriaCentro).GetField("_claveEntrada", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cut.Instance)!;

    public enum BotonDeRegistro { Entrada, Salida, SoloSalida }

    [Theory]
    [InlineData(BotonDeRegistro.Entrada)]
    [InlineData(BotonDeRegistro.Salida)]
    [InlineData(BotonDeRegistro.SoloSalida)]
    public async Task Un_clic_sobre_una_credencial_que_llega_con_la_siguiente_ya_comprobada_no_registra_a_ninguna(BotonDeRegistro boton)
    {
        var dto = boton == BotonDeRegistro.SoloSalida
            ? ComprobacionCredencialDto.NoValida with { SoloSalida = true, EntradaAbiertaId = EntradaId, Nombre = "Lucía Ferrer Gil" }
            : Dto(ResultadoComprobacionCredencial.Autorizado, dentroDesde: boton == BotonDeRegistro.Entrada ? null : EntroEnUtc);
        var accion = boton == BotonDeRegistro.Entrada ? "registrar-entrada" : "registrar-salida";
        _mediador.Comprobacion = Result.Exito(dto);
        var cut = await AbrirAsync();
        await LeerAsync(cut);
        var botonDeA = cut.FindComponents<Boton>()
            .Single(b => b.Instance.AtributosAdicionales?.GetValueOrDefault("data-accion") is string a && a == accion).Instance;
        var clicDeA = botonDeA.OnClick;

        _mediador.Comprobacion = Result.Exito(dto with { Nombre = "Marcos Gil Soto" });
        await LeerAsync(cut, Siguiente);
        cut.WaitForAssertion(() => cut.Find("[data-dato=nombre]").TextContent.Should().Be("Marcos Gil Soto"), Plazo);

        // Lo que el botón de A capturó al pintarse: no vale para la comprobación de B, y se dice.
        await cut.InvokeAsync(() => clicDeA.InvokeAsync());
        Enviadas<RegistrarEntradaCommand>().Should().BeEmpty();
        Enviadas<RegistrarSalidaCommand>().Should().BeEmpty();
        cut.Find(".alerta-formulario").TextContent.Should().Contain("No se ha registrado nada");

        // El propio botón de A: sin @key sería ya el de B, y su clic registraría a B.
        var alPulsar = typeof(Boton).GetMethod("AlPulsarAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await cut.InvokeAsync(() => (Task)alPulsar.Invoke(botonDeA, null)!);
        Enviadas<RegistrarEntradaCommand>().Should().BeEmpty();
        Enviadas<RegistrarSalidaCommand>().Should().BeEmpty();

        // El botón de B sigue valiendo.
        cut.Find($"[data-accion={accion}]").Click();
        await EsperarEnviadasAsync(cut, () => Enviadas<RegistrarEntradaCommand>().Select(c => c.Token)
            .Concat(Enviadas<RegistrarSalidaCommand>().Select(c => c.Token)).Should().Equal(Siguiente));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Al_borrar_el_codigo_sin_comprobar_vuelve_a_valer_lo_comprobado(string campo)
    {
        var cut = await AbrirAsync();
        await LeerAsync(cut);
        cut.Find("[data-pieza=porteria-codigo]").Input(Siguiente);
        cut.FindAll("[data-pieza=porteria-resultado], [data-accion=registrar-entrada]").Should().BeEmpty("control: con el código escrito estaba retirado");
        cut.Find("[data-pieza=porteria-codigo]").Input(campo);

        cut.Find("[data-pieza=porteria-resultado]").ClassList.Should().Contain("porteria-verde");
        cut.Find("[data-accion=registrar-entrada]").Click();
        await EsperarEnviadasAsync(cut, () => Enviadas<RegistrarEntradaCommand>().Should().ContainSingle().Which.Token.Should().Be(CodigoLeido));
    }

    [Fact]
    public async Task Mientras_se_comprueba_otra_credencial_no_queda_a_la_vista_el_resultado_anterior()
    {
        var cut = await AbrirAsync();
        await LeerAsync(cut);

        var retenida = Retencion();
        _mediador.RetenerPrimeraComprobacion = retenida;
        var enVuelo = Intro(cut, Siguiente);
        await EsperarEnviadasAsync(cut, () => Enviadas<ComprobarCredencialQuery>().Should().HaveCount(2));
        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=porteria-comprobando]").Should().ContainSingle(), Plazo);
        cut.FindAll("[data-pieza=porteria-resultado], [data-accion^=registrar-]").Should().BeEmpty();
        cut.Find("[data-pieza=porteria-anuncio]").GetAttribute("aria-live").Should().Be("polite",
            "la región viva no se retira con el resultado: el veredicto siguiente se anuncia");

        retenida.SetResult();
        await enVuelo;
        cut.WaitForAssertion(() => cut.Find("[data-pieza=porteria-resultado]").GetAttribute("data-anterior").Should().Be("no"), Plazo);
    }

    [Fact]
    public async Task Tras_un_corte_la_entrada_y_la_salida_llevan_claves_distintas()
    {
        // Una entrada que llegó a escribirse pero volvió con un corte, seguida de «Registrar salida»: con la misma clave, el
        // backend respondería ClaveYaUsada a la salida para siempre, porque el tipo es distinto.
        _mediador.Comprobacion = Result.Exito(Dto(ResultadoComprobacionCredencial.Autorizado));
        _mediador.FallosDeRedPendientes = 1;
        var cut = await AbrirAsync();
        await LeerAsync(cut);

        cut.Find("[data-accion=registrar-entrada]").Click();
        cut.WaitForAssertion(() => cut.Find(".alerta-formulario").TextContent.Should().Contain("No se pudo completar"), Plazo);
        _mediador.Comprobacion = Result.Exito(Dto(ResultadoComprobacionCredencial.Autorizado, dentroDesde: EntroEnUtc));
        await LeerAsync(cut);
        var claveEntradaActual = (Guid)ComprobacionVigente(cut);
        cut.FindAll("[data-accion=registrar-entrada]").Should().BeEmpty();
        cut.Find("[data-accion=registrar-salida]").Click();
        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=porteria-confirmacion]").Should().ContainSingle(), Plazo);

        var entrada = Enviadas<RegistrarEntradaCommand>().Should().ContainSingle().Which;
        var salida = Enviadas<RegistrarSalidaCommand>().Should().ContainSingle().Which;
        salida.ClaveIdempotencia.Should().NotBe(entrada.ClaveIdempotencia);
        salida.ClaveIdempotencia.Should().NotBe(claveEntradaActual, "cada movimiento tiene su propia clave en la misma comprobación");
    }

    [Fact]
    public async Task Una_lectura_con_otra_comprobacion_en_vuelo_no_se_pierde_y_se_comprueba_al_terminar()
    {
        var retenida = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.RetenerPrimeraComprobacion = retenida;
        var cut = await AbrirAsync();

        cut.Find("[data-pieza=porteria-codigo]").Input(CodigoLeido);
        var primera = cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        await EsperarEnviadasAsync(cut, () => Enviadas<ComprobarCredencialQuery>().Should().ContainSingle());
        cut.WaitForAssertion(() => cut.Find("[data-pieza=porteria-codigo]").GetAttribute("value").Should().BeEmpty(
            "un lector USB escribe detrás de lo que haya: la lectura se consume antes de esperar la respuesta"), Plazo);

        // Cola en el torno: la credencial siguiente se lee antes de que vuelva la respuesta de la primera, en el campo ya vacío.
        cut.Find("[data-pieza=porteria-codigo]").Input(Siguiente);
        await cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        Enviadas<ComprobarCredencialQuery>().Should().ContainSingle("la segunda espera a que termine la primera");

        retenida.SetResult();
        await primera;
        await EsperarEnviadasAsync(cut, () => Enviadas<ComprobarCredencialQuery>().Select(q => q.Token).Should().Equal(CodigoLeido, Siguiente));
        cut.WaitForAssertion(() => cut.Find("[data-pieza=porteria-codigo]").GetAttribute("value").Should().BeEmpty(), Plazo);

        cut.Find("[data-accion=registrar-entrada]").Click();
        await EsperarEnviadasAsync(cut, () => Enviadas<RegistrarEntradaCommand>().Should().ContainSingle()
            .Which.Token.Should().Be(Siguiente, "lo que se registra es la última credencial leída"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_lectura_con_un_registro_en_vuelo_no_tapa_el_resultado_del_registro(bool registroFalla)
    {
        var cut = await AbrirAsync();
        await LeerAsync(cut);

        var retenido = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.RetenerPrimerRegistro = retenido;
        if (registroFalla)
            _mediador.Registro = Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.EntradaNoAutorizada);
        var registro = cut.Find("[data-accion=registrar-entrada]").ClickAsync(new MouseEventArgs());
        await EsperarEnviadasAsync(cut, () => Enviadas<RegistrarEntradaCommand>().Should().ContainSingle());

        cut.Find("[data-pieza=porteria-codigo]").Input(Siguiente);
        await cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        retenido.SetResult();
        await registro;

        if (registroFalla)
        {
            // El aviso del registro fallido se queda a la vista y la lectura siguiente espera en el campo a otro Intro.
            cut.WaitForAssertion(() => cut.Find(".alerta-formulario").TextContent
                .Should().Contain("No puede entrar: no se ha registrado la entrada."), Plazo);
            Enviadas<ComprobarCredencialQuery>().Should().ContainSingle("tras un registro fallido no se encadena la lectura siguiente");
            cut.Find("[data-pieza=porteria-codigo]").GetAttribute("value").Should().Be(Siguiente);
        }
        else
        {
            await EsperarEnviadasAsync(cut, () => Enviadas<ComprobarCredencialQuery>().Select(q => q.Token).Should().Equal(CodigoLeido, Siguiente));
            cut.WaitForAssertion(() => cut.FindAll("[data-pieza=porteria-resultado]").Should().ContainSingle(), Plazo);
            cut.Find("[data-pieza=porteria-confirmacion]").TextContent.Should().Be("Entrada de Lucía Ferrer Gil registrada.",
                "la comprobación encadenada no borra la confirmación del registro anterior");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_el_servidor_rechaza_la_entrada_no_queda_a_la_vista_el_veredicto_que_la_permitia(bool credencialNoValida)
    {
        var cut = await AbrirAsync();
        await LeerAsync(cut);
        cut.Find("[data-pieza=porteria-resultado]").GetAttribute("data-estado").Should().Be("verde");

        _mediador.Registro = Result.Fallo<RegistroAccesoDto>(credencialNoValida
            ? RegistroAccesoErrores.CredencialNoValida
            : RegistroAccesoErrores.EntradaNoAutorizada);
        await cut.Find("[data-accion=registrar-entrada]").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.FindAll(".alerta-formulario").Should().ContainSingle(), Plazo);
        cut.FindAll("[data-estado=verde]").Should().BeEmpty("el servidor ha dicho que no puede entrar");
        cut.FindAll("[data-accion=registrar-entrada]").Should().BeEmpty();
        (cut.Find("[data-pieza=porteria-codigo]").GetAttribute("value") ?? "").Should().Be(credencialNoValida ? "" : CodigoLeido,
            "con la entrada rechazada el código vuelve al campo para ver el veredicto actual; con la credencial no válida, no");
    }

    [Fact]
    public async Task Un_registro_pedido_con_una_lectura_en_vuelo_no_se_envia_ni_pierde_el_Intro_que_espera()
    {
        _mediador.Comprobacion = Result.Exito(Dto(ResultadoComprobacionCredencial.NoAutorizado, dentroDesde: EntroEnUtc));
        var cut = await AbrirAsync();
        await LeerAsync(cut);

        _mediador.Comprobacion = Result.Exito(Dto(ResultadoComprobacionCredencial.Autorizado));
        var retenida = Retencion();
        _mediador.RetenerPrimeraComprobacion = retenida;
        var enVuelo = Intro(cut, Siguiente);
        await EsperarEnviadasAsync(cut, () => Enviadas<ComprobarCredencialQuery>().Should().HaveCount(2));
        cut.WaitForAssertion(() => cut.FindAll("[data-accion^=registrar-]").Should().BeEmpty(
            "con otra lectura en vuelo no se registra sobre lo que está a punto de cambiar"), Plazo);

        await Intro(cut, Tercera);
        // El clic que llega igualmente (el botón se deshabilita en el navegador tras el render): no envía nada.
        var registrarSalida = typeof(PorteriaCentro).GetMethod("RegistrarSalidaAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await cut.InvokeAsync(() => (Task)registrarSalida.Invoke(cut.Instance, [ComprobacionVigente(cut)])!);

        retenida.SetResult();
        await enVuelo;
        await EsperarEnviadasAsync(cut, () => Enviadas<ComprobarCredencialQuery>().Select(q => q.Token)
            .Should().Equal(CodigoLeido, Siguiente, Tercera));
        Enviadas<RegistrarSalidaCommand>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(ResultadoComprobacionCredencial.NoAutorizado)]
    [InlineData(ResultadoComprobacionCredencial.CredencialNoValida)]
    public async Task Un_rojo_con_otra_lectura_en_cola_sigue_a_la_vista_hasta_que_se_comprueba_la_siguiente(ResultadoComprobacionCredencial rojo)
    {
        _mediador.Comprobacion = Result.Exito(rojo == ResultadoComprobacionCredencial.CredencialNoValida
            ? ComprobacionCredencialDto.NoValida
            : Dto(rojo, dentroDesde: EntroEnUtc));
        var retenida = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.RetenerPrimeraComprobacion = retenida;
        var cut = await AbrirAsync();

        cut.Find("[data-pieza=porteria-codigo]").Input(CodigoLeido);
        var primera = cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        await EsperarEnviadasAsync(cut, () => Enviadas<ComprobarCredencialQuery>().Should().ContainSingle());
        cut.Find("[data-pieza=porteria-codigo]").Input(Siguiente);
        await cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        retenida.SetResult();
        await primera;

        cut.WaitForAssertion(() => cut.Find("[data-pieza=porteria-resultado]").GetAttribute("data-estado").Should().Be("rojo"), Plazo);
        Enviadas<ComprobarCredencialQuery>().Should().ContainSingle("tras un veredicto rojo no se encadena la lectura siguiente");
        cut.Find("[data-pieza=porteria-codigo]").GetAttribute("value").Should().Be(Siguiente);

        // Una tercera lectura escrita encima no retira el rojo que nadie ha podido ver, y se dice que es de la anterior.
        cut.Find("[data-pieza=porteria-codigo]").Input(Tercera);
        var aLaVista = cut.Find("[data-pieza=porteria-resultado]");
        aLaVista.GetAttribute("data-estado").Should().Be("rojo");
        aLaVista.GetAttribute("data-anterior").Should().Be("si");
        aLaVista.QuerySelector("h2")!.TextContent.Trim().Should().StartWith("Credencial anterior: ");
        if (rojo == ResultadoComprobacionCredencial.NoAutorizado)
            aLaVista.QuerySelector("[data-accion=registrar-salida]")!.HasAttribute("disabled").Should().BeTrue();
        else
            aLaVista.QuerySelectorAll("button").Should().BeEmpty();

        await cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        await EsperarEnviadasAsync(cut, () => Enviadas<ComprobarCredencialQuery>().Select(q => q.Token).Should().Equal(CodigoLeido, Tercera));
    }

    [Theory]
    [InlineData(ResultadoComprobacionCredencial.Autorizado)]
    [InlineData(ResultadoComprobacionCredencial.AutorizadoEnTolerancia)]
    public async Task Un_verde_o_un_ambar_que_llega_con_otro_codigo_a_medio_escribir_no_se_pinta(ResultadoComprobacionCredencial resultado)
    {
        _mediador.Comprobacion = Result.Exito(Dto(resultado));
        var retenida = Retencion();
        _mediador.RetenerPrimeraComprobacion = retenida;
        var cut = await AbrirAsync();

        cut.Find("[data-pieza=porteria-codigo]").Input(CodigoLeido);
        var primera = cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        await EsperarEnviadasAsync(cut, () => Enviadas<ComprobarCredencialQuery>().Should().ContainSingle());
        cut.Find("[data-pieza=porteria-codigo]").Input(Siguiente);
        retenida.SetResult();
        await primera;

        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=porteria-comprobando]").Should().BeEmpty(), Plazo);
        cut.FindAll("[data-pieza=porteria-resultado]").Should().BeEmpty();
        cut.FindAll("[data-pieza=porteria-codigo-sin-comprobar]").Should().ContainSingle();
    }

    [Fact]
    public async Task Un_rojo_de_solo_salida_no_se_retira_si_la_lectura_siguiente_llega_antes_de_terminar_de_comprobarlo()
    {
        _mediador.Comprobacion = Result.Exito(
            ComprobacionCredencialDto.NoValida with { SoloSalida = true, EntradaAbiertaId = EntradaId, Nombre = "Lucía Ferrer Gil" });
        var cut = await AbrirAsync();
        var recarga = Retencion();
        _mediador.RetenerPrimeraCarga = recarga;

        cut.Find("[data-pieza=porteria-codigo]").Input(CodigoLeido);
        var primera = cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        cut.WaitForAssertion(() => cut.Find("[data-pieza=porteria-resultado]"), Plazo);
        cut.Find("[data-pieza=porteria-codigo]").Input(Siguiente);
        cut.Find("[data-pieza=porteria-resultado]").GetAttribute("data-estado").Should().Be("rojo");
        recarga.SetResult();
        await primera;

        cut.Find("[data-pieza=porteria-resultado]").GetAttribute("data-anterior").Should().Be("si");
    }

    [Fact]
    public async Task Registrar_entrada_no_envia_nada_si_lo_comprobado_no_deja_entrar_aunque_el_clic_llegue_al_manejador()
    {
        _mediador.Comprobacion = Result.Exito(Dto(ResultadoComprobacionCredencial.NoAutorizado));
        var cut = await AbrirAsync();
        await LeerAsync(cut);
        cut.FindAll("[data-accion=registrar-entrada]").Should().BeEmpty();

        // Un clic que salió del navegador cuando el botón aún estaba pintado llega al manejador con lo comprobado ya en rojo.
        var manejador = typeof(PorteriaCentro).GetMethod("RegistrarEntradaAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        manejador.Should().NotBeNull();
        await cut.InvokeAsync(() => (Task)manejador!.Invoke(cut.Instance, [ComprobacionVigente(cut)])!);

        Enviadas<RegistrarEntradaCommand>().Should().BeEmpty("la guarda de la entrada está también en el manejador");
        cut.FindAll("[data-pieza=porteria-confirmacion]").Should().BeEmpty();
    }

    [Fact]
    public async Task Si_Blazor_reutiliza_la_pagina_con_otro_Centro_recarga_y_no_arrastra_lo_del_anterior()
    {
        _mediador.MisCentros = [new(CentroId, "Planta Zaragoza Norte"), new(OtroCentroId, "Planta Huesca Sur")];
        var cut = await AbrirAsync();
        await LeerAsync(cut);
        cut.Find("[data-pieza=porteria-codigo]").Input("TALVEG-QR-PRUEBA-0002");

        cut.Render(p => p.Add(c => c.CentroId, CentroId));
        Enviadas<ObtenerMisCentrosDeControlAccesoQuery>().Should().ContainSingle("con el mismo Centro no se recarga");
        // Con otro código escrito el veredicto está retirado, no perdido: el mismo Centro no vacía el campo ni lo comprobado.
        cut.FindAll("[data-pieza=porteria-resultado]").Should().BeEmpty();
        cut.Find("[data-pieza=porteria-codigo]").GetAttribute("value").Should().Be("TALVEG-QR-PRUEBA-0002");
        cut.Find("[data-pieza=porteria-codigo]").Input(string.Empty);
        cut.FindAll("[data-pieza=porteria-resultado]").Should().ContainSingle();
        cut.Find("[data-pieza=porteria-codigo]").Input("TALVEG-QR-PRUEBA-0002");

        cut.Render(p => p.Add(c => c.CentroId, OtroCentroId));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Planta Huesca Sur").And.NotContain("Planta Zaragoza Norte"), Plazo);
        Enviadas<ObtenerMisCentrosDeControlAccesoQuery>().Should().HaveCount(2);
        cut.FindAll("[data-pieza=porteria-resultado]").Should().BeEmpty("lo comprobado en el Centro anterior no se queda en pantalla");
        cut.Find("[data-pieza=porteria-codigo]").GetAttribute("value").Should().BeEmpty();

        await LeerAsync(cut);
        Enviadas<ComprobarCredencialQuery>().Last().CentroId.Should().Be(OtroCentroId);
    }

    [Fact]
    public async Task Si_Blazor_reutiliza_la_pagina_con_un_Centro_no_asignado_muestra_el_estado_de_no_asignado()
    {
        var cut = await AbrirAsync();
        await LeerAsync(cut);

        cut.Render(p => p.Add(c => c.CentroId, OtroCentroId));

        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=porteria-no-asignado]").Should().ContainSingle(), Plazo);
        cut.FindAll("[data-pieza=porteria-resultado], [data-pieza=porteria-codigo]").Should().BeEmpty();
    }

    // Las pruebas de cambio de Centro con una petición del anterior en vuelo cubren cada continuación de la página (éxito, fallo,
    // catch y finally de la carga, la comprobación y el registro, y lo que se encadena detrás): cada una falla si su continuación
    // tocase el estado sin comprobar la generación.
    private const string Siguiente = "TALVEG-QR-PRUEBA-0002";
    private const string Tercera = "TALVEG-QR-PRUEBA-0003";

    private static TaskCompletionSource Retencion() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void DosCentros() =>
        _mediador.MisCentros = [new(CentroId, "Planta Zaragoza Norte"), new(OtroCentroId, "Planta Huesca Sur")];

    private static void CambiarAlOtroCentro(IRenderedComponent<PorteriaCentro> cut)
    {
        cut.Render(p => p.Add(c => c.CentroId, OtroCentroId));
        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=porteria-codigo]").Should().ContainSingle(), Plazo);
        cut.Markup.Should().Contain("Planta Huesca Sur");
    }

    /// <summary>Escribe el código y pulsa Intro; devuelve el manejador en curso (termina cuando termina lo que dispara).</summary>
    private static Task Intro(IRenderedComponent<PorteriaCentro> cut, string codigo)
    {
        cut.Find("[data-pieza=porteria-codigo]").Input(codigo);
        return cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
    }

    private static void Soltar(TaskCompletionSource retenida, bool conExcepcion)
    {
        if (conExcepcion)
            retenida.SetException(new HttpRequestException("corte de red simulado"));
        else
            retenida.SetResult();
    }

    [Theory]
    [InlineData("exito")]
    [InlineData("sin-capacidad")]
    [InlineData("error")]
    [InlineData("excepcion")]
    public async Task Lo_que_vuelve_de_una_comprobacion_del_Centro_anterior_no_se_pinta_en_el_nuevo(string respuesta)
    {
        DosCentros();
        _mediador.ComprobacionEnCentro[CentroId] = respuesta switch
        {
            "sin-capacidad" => Result.Fallo<ComprobacionCredencialDto>(AutorizacionInboundErrores.SinCapacidad),
            "error" => Result.Fallo<ComprobacionCredencialDto>(Error.Crear("Otro.Codigo", "Mensaje interno del backend")),
            _ => Result.Exito(Dto(ResultadoComprobacionCredencial.Autorizado)),
        };
        var retenida = Retencion();
        _mediador.RetenerPrimeraComprobacion = retenida;
        var cut = await AbrirAsync();

        var primera = Intro(cut, CodigoLeido);
        await EsperarEnviadasAsync(cut, () => Enviadas<ComprobarCredencialQuery>().Should().ContainSingle());
        CambiarAlOtroCentro(cut);

        Soltar(retenida, conExcepcion: respuesta == "excepcion");
        await primera;
        await DejarTerminarAsync(cut);

        cut.FindAll("[data-pieza=porteria-resultado]").Should().BeEmpty("la respuesta era del Centro anterior");
        cut.FindAll("[data-accion=registrar-entrada], [data-accion=registrar-salida]").Should().BeEmpty();
        cut.FindAll(".alerta-formulario").Should().BeEmpty("el fallo era de la comprobación del Centro anterior");
        cut.FindAll("[data-pieza=porteria-no-asignado]").Should().BeEmpty("el Centro nuevo sí está asignado");
        cut.Find("[data-pieza=porteria-codigo]").GetAttribute("value").Should().BeEmpty(
            "el código leído en el Centro anterior no vuelve al campo del nuevo");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_carga_del_Centro_anterior_que_vuelve_tarde_no_pisa_el_Centro_nuevo(bool cargaFalla)
    {
        // La carga del Centro anterior responde con otra lista, sin el Centro nuevo: si su respuesta tardía se aplicase, el Centro
        // nuevo saldría como no asignado o con el nombre del anterior, según con qué Centro se buscase en ella.
        _mediador.MisCentrosDeLaPrimeraCarga = [new(CentroId, "Planta Zaragoza Norte")];
        DosCentros();
        var retenida = Retencion();
        _mediador.RetenerPrimeraCarga = retenida;
        var cut = Render<PorteriaCentro>(p => p.Add(c => c.CentroId, CentroId));
        await EsperarEnviadasAsync(cut, () => Enviadas<ObtenerMisCentrosDeControlAccesoQuery>().Should().ContainSingle());

        CambiarAlOtroCentro(cut);
        Soltar(retenida, conExcepcion: cargaFalla);
        await DejarTerminarAsync(cut);

        cut.Markup.Should().Contain("Planta Huesca Sur").And.NotContain("Planta Zaragoza Norte",
            "la carga del Centro anterior se descarta");
        cut.FindAll("[data-pieza=porteria-no-asignado]").Should().BeEmpty("el Centro nuevo sí está asignado");
        cut.Markup.Should().NotContain("No se pudo abrir la portería", "el fallo era de la carga del Centro anterior");
        await LeerAsync(cut);
        Enviadas<ComprobarCredencialQuery>().Should().ContainSingle().Which.CentroId.Should().Be(OtroCentroId);
    }

    [Fact]
    public async Task Una_carga_del_Centro_anterior_que_termina_no_da_por_cargado_el_Centro_nuevo()
    {
        DosCentros();
        var anterior = Retencion();
        var nueva = Retencion();
        _mediador.CargasRetenidas.Enqueue(anterior);
        _mediador.CargasRetenidas.Enqueue(nueva);
        var cut = Render<PorteriaCentro>(p => p.Add(c => c.CentroId, CentroId));
        await EsperarEnviadasAsync(cut, () => Enviadas<ObtenerMisCentrosDeControlAccesoQuery>().Should().ContainSingle());
        cut.Render(p => p.Add(c => c.CentroId, OtroCentroId));
        await EsperarEnviadasAsync(cut, () => Enviadas<ObtenerMisCentrosDeControlAccesoQuery>().Should().HaveCount(2));

        anterior.SetResult();
        await DejarTerminarAsync(cut);

        cut.Markup.Should().Contain("esqueleto", "la carga del Centro nuevo sigue en vuelo");
        cut.FindAll("[data-pieza=porteria-codigo]").Should().BeEmpty();

        nueva.SetResult();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Planta Huesca Sur").And.NotContain("esqueleto"), Plazo);
    }

    [Fact]
    public async Task Una_comprobacion_del_Centro_anterior_que_termina_no_apaga_la_del_Centro_nuevo()
    {
        DosCentros();
        var anterior = Retencion();
        var nueva = Retencion();
        _mediador.ComprobacionesRetenidas.Enqueue(anterior);
        _mediador.ComprobacionesRetenidas.Enqueue(nueva);
        var cut = await AbrirAsync();
        var primera = Intro(cut, CodigoLeido);
        await EsperarEnviadasAsync(cut, () => Enviadas<ComprobarCredencialQuery>().Should().ContainSingle());
        CambiarAlOtroCentro(cut);

        // El Centro nuevo no espera a la comprobación del anterior: la suya sale enseguida.
        var segunda = Intro(cut, Siguiente);
        await EsperarEnviadasAsync(cut, () => Enviadas<ComprobarCredencialQuery>().Should().HaveCount(2));
        anterior.SetResult();
        await primera;
        await DejarTerminarAsync(cut);

        cut.Find("[data-accion=comprobar]").HasAttribute("disabled").Should().BeTrue("la comprobación del Centro nuevo sigue en vuelo");
        await Intro(cut, Tercera);
        Enviadas<ComprobarCredencialQuery>().Should().HaveCount(2, "con una comprobación en vuelo, la lectura siguiente espera su turno");

        nueva.SetResult();
        await segunda;
        await EsperarEnviadasAsync(cut, () => Enviadas<ComprobarCredencialQuery>().Select(q => q.Token).Should().Equal(CodigoLeido, Siguiente, Tercera));
        Enviadas<ComprobarCredencialQuery>().Skip(1).Should().OnlyContain(q => q.CentroId == OtroCentroId);
    }

    [Fact]
    public async Task Una_comprobacion_del_Centro_anterior_que_termina_no_encadena_ni_borra_la_lectura_pendiente_del_nuevo()
    {
        DosCentros();
        var anterior = Retencion();
        var nueva = Retencion();
        _mediador.ComprobacionesRetenidas.Enqueue(anterior);
        _mediador.ComprobacionesRetenidas.Enqueue(nueva);
        var cut = await AbrirAsync();
        var primera = Intro(cut, CodigoLeido);
        await EsperarEnviadasAsync(cut, () => Enviadas<ComprobarCredencialQuery>().Should().ContainSingle());
        CambiarAlOtroCentro(cut);

        // Cola en el torno del Centro nuevo: la tercera lectura queda pendiente de la comprobación que sigue en vuelo.
        var segunda = Intro(cut, Siguiente);
        await EsperarEnviadasAsync(cut, () => Enviadas<ComprobarCredencialQuery>().Should().HaveCount(2));
        await Intro(cut, Tercera);
        anterior.SetResult();
        await primera;
        await DejarTerminarAsync(cut);

        Enviadas<ComprobarCredencialQuery>().Should().HaveCount(2,
            "la comprobación del Centro anterior no encadena la lectura pendiente del nuevo en paralelo con la que sigue en vuelo");

        nueva.SetResult();
        await segunda;
        await EsperarEnviadasAsync(cut, () => Enviadas<ComprobarCredencialQuery>().Select(q => q.Token).Should().Equal(new[] { CodigoLeido, Siguiente, Tercera },
            "la lectura pendiente del Centro nuevo no se pierde"));
    }

    [Theory]
    [InlineData("exito")]
    [InlineData("sin-capacidad")]
    [InlineData("entrada-no-autorizada")]
    [InlineData("clave-ya-usada")]
    [InlineData("excepcion")]
    public async Task Un_registro_del_Centro_anterior_que_vuelve_tarde_no_se_pinta_en_el_nuevo(string respuesta)
    {
        DosCentros();
        var cut = await AbrirAsync();
        await LeerAsync(cut);
        var retenido = Retencion();
        _mediador.RetenerPrimerRegistro = retenido;
        _mediador.Registro = respuesta switch
        {
            "sin-capacidad" => Result.Fallo<RegistroAccesoDto>(AutorizacionInboundErrores.SinCapacidad),
            "entrada-no-autorizada" => Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.EntradaNoAutorizada),
            "clave-ya-usada" => Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.ClaveYaUsada),
            _ => null,
        };
        var registro = cut.Find("[data-accion=registrar-entrada]").ClickAsync(new MouseEventArgs());
        await EsperarEnviadasAsync(cut, () => Enviadas<RegistrarEntradaCommand>().Should().ContainSingle());

        // En el Centro nuevo se lee otra credencial (ámbar) mientras el registro del anterior sigue en vuelo.
        CambiarAlOtroCentro(cut);
        _mediador.ComprobacionEnCentro[OtroCentroId] = Result.Exito(Dto(ResultadoComprobacionCredencial.AutorizadoEnTolerancia));
        await LeerAsync(cut, Siguiente);
        cut.Find("[data-pieza=porteria-resultado]").GetAttribute("data-estado").Should().Be("ambar");

        Soltar(retenido, conExcepcion: respuesta == "excepcion");
        await registro;
        await DejarTerminarAsync(cut);

        cut.FindAll("[data-pieza=porteria-no-asignado]").Should().BeEmpty("el Centro nuevo sí está asignado");
        cut.FindAll("[data-pieza=porteria-confirmacion]").Should().BeEmpty("la confirmación era del Centro anterior");
        cut.FindAll(".alerta-formulario").Should().BeEmpty("el rechazo o el fallo eran del registro del Centro anterior");
        cut.Find("[data-pieza=porteria-resultado]").GetAttribute("data-estado").Should().Be("ambar",
            "lo comprobado en el Centro nuevo sigue a la vista: el registro del anterior no lo olvida");
        cut.FindAll("[data-accion=registrar-entrada]").Should().ContainSingle();
    }

    [Fact]
    public async Task Un_registro_del_Centro_anterior_que_termina_no_apaga_el_del_Centro_nuevo()
    {
        DosCentros();
        var cut = await AbrirAsync();
        await LeerAsync(cut);
        var anterior = Retencion();
        var nuevo = Retencion();
        _mediador.RegistrosRetenidos.Enqueue(anterior);
        _mediador.RegistrosRetenidos.Enqueue(nuevo);
        var registroAnterior = cut.Find("[data-accion=registrar-entrada]").ClickAsync(new MouseEventArgs());
        await EsperarEnviadasAsync(cut, () => Enviadas<RegistrarEntradaCommand>().Should().ContainSingle());

        CambiarAlOtroCentro(cut);
        await LeerAsync(cut, Siguiente);
        var registroNuevo = cut.Find("[data-accion=registrar-entrada]").ClickAsync(new MouseEventArgs());
        await EsperarEnviadasAsync(cut, () => Enviadas<RegistrarEntradaCommand>().Should().HaveCount(2));
        anterior.SetResult();
        await registroAnterior;
        await DejarTerminarAsync(cut);

        cut.Find("[data-accion=registrar-entrada]").HasAttribute("disabled").Should().BeTrue("el registro del Centro nuevo sigue en vuelo");
        await Intro(cut, Tercera);
        Enviadas<ComprobarCredencialQuery>().Should().HaveCount(2, "con un registro en vuelo, la lectura siguiente espera su turno");

        nuevo.SetResult();
        await registroNuevo;
        await EsperarEnviadasAsync(cut, () => Enviadas<ComprobarCredencialQuery>().Select(q => q.Token).Should().Equal(CodigoLeido, Siguiente, Tercera));
        cut.Find("[data-pieza=porteria-confirmacion]").TextContent.Should().Be("Entrada de Lucía Ferrer Gil registrada.");
        Enviadas<RegistrarEntradaCommand>().Last().CentroId.Should().Be(OtroCentroId);
    }

    [Fact]
    public async Task Un_registro_del_Centro_anterior_que_termina_no_borra_la_lectura_pendiente_del_nuevo()
    {
        DosCentros();
        // En el Centro nuevo, rojo: solo se ofrece la salida, y tras un rojo no se encadena; tras registrar la salida, sí.
        _mediador.ComprobacionEnCentro[OtroCentroId] = Result.Exito(Dto(ResultadoComprobacionCredencial.NoAutorizado, dentroDesde: EntroEnUtc));
        var cut = await AbrirAsync();
        await LeerAsync(cut);
        var anterior = Retencion();
        var nuevo = Retencion();
        _mediador.RegistrosRetenidos.Enqueue(anterior);
        _mediador.RegistrosRetenidos.Enqueue(nuevo);
        var registroAnterior = cut.Find("[data-accion=registrar-entrada]").ClickAsync(new MouseEventArgs());
        await EsperarEnviadasAsync(cut, () => Enviadas<RegistrarEntradaCommand>().Should().ContainSingle());

        CambiarAlOtroCentro(cut);
        await LeerAsync(cut, Siguiente);
        cut.Find("[data-pieza=porteria-resultado]").GetAttribute("data-estado").Should().Be("rojo");
        var salida = cut.Find("[data-accion=registrar-salida]").ClickAsync(new MouseEventArgs());
        await EsperarEnviadasAsync(cut, () => Enviadas<RegistrarSalidaCommand>().Should().ContainSingle());
        await Intro(cut, Tercera);
        anterior.SetResult();
        await registroAnterior;
        await DejarTerminarAsync(cut);
        Enviadas<ComprobarCredencialQuery>().Should().HaveCount(2, "la lectura espera a que termine el registro de salida");

        nuevo.SetResult();
        await salida;
        await EsperarEnviadasAsync(cut, () => Enviadas<ComprobarCredencialQuery>().Select(q => q.Token).Should().Equal(new[] { CodigoLeido, Siguiente, Tercera },
            "el registro del Centro anterior no borra la lectura que esperaba en el nuevo"));
    }

    private ElementReference CampoActual(IRenderedComponent<PorteriaCentro> cut) =>
        (ElementReference)typeof(PorteriaCentro).GetField("_campo", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cut.Instance)!;

    private List<JSRuntimeInvocation> Focos() =>
        JSInterop.Invocations.Where(i => i.Identifier.EndsWith("domWrapper.focus", StringComparison.Ordinal)).ToList();

    [Theory]
    [InlineData("comprobar")]
    [InlineData("registrar")]
    public async Task El_foco_va_al_campo_del_Centro_vigente_y_una_operacion_del_anterior_no_lo_pide(string operacion)
    {
        DosCentros();
        var cut = await AbrirAsync();
        cut.WaitForAssertion(() => Focos().Should().ContainSingle(), Plazo);
        var campoAnterior = CampoActual(cut);
        Focos()[0].Arguments[0].Should().Be(campoAnterior);

        var retenida = Retencion();
        Task enVuelo;
        if (operacion == "comprobar")
        {
            _mediador.RetenerPrimeraComprobacion = retenida;
            enVuelo = Intro(cut, CodigoLeido);
            await EsperarEnviadasAsync(cut, () => Enviadas<ComprobarCredencialQuery>().Should().ContainSingle());
        }
        else
        {
            await LeerAsync(cut);
            _mediador.RetenerPrimerRegistro = retenida;
            enVuelo = cut.Find("[data-accion=registrar-entrada]").ClickAsync(new MouseEventArgs());
            await EsperarEnviadasAsync(cut, () => Enviadas<RegistrarEntradaCommand>().Should().ContainSingle());
        }
        var antes = Focos().Count;

        var cargaNueva = Retencion();
        _mediador.CargasRetenidas.Enqueue(cargaNueva);
        cut.Render(p => p.Add(c => c.CentroId, OtroCentroId));
        await EsperarEnviadasAsync(cut, () => Enviadas<ObtenerMisCentrosDeControlAccesoQuery>().Should().HaveCount(2));
        await DejarTerminarAsync(cut);
        // Lo impide la guarda de generación de la operación en vuelo; CampoPintado y el _enfocar = false del cambio de Centro son
        // defensa en profundidad que este test no aísla.
        Focos().Should().HaveCount(antes, "mientras carga el Centro nuevo no se pide foco");

        cargaNueva.SetResult();
        cut.WaitForAssertion(() => Focos().Should().HaveCount(antes + 1), Plazo);
        var campoNuevo = CampoActual(cut);
        campoNuevo.Id.Should().NotBe(campoAnterior.Id, "el Centro nuevo pinta su propio campo");
        Focos()[^1].Arguments[0].Should().Be(campoNuevo);

        retenida.SetResult();
        await enVuelo;
        await DejarTerminarAsync(cut);
        Focos().Should().HaveCount(antes + 1, "la operación del Centro anterior no pide foco en el nuevo");

        await LeerAsync(cut, Siguiente);
        cut.WaitForAssertion(() => Focos().Should().HaveCount(antes + 2), Plazo);
        Focos()[^1].Arguments[0].Should().Be(CampoActual(cut), "tras una operación vigente el foco vuelve al campo");
    }

    [Fact]
    public async Task Un_foco_que_falla_en_el_navegador_no_tumba_la_porteria()
    {
        JSInterop.SetupVoid(i => i.Identifier.EndsWith("domWrapper.focus", StringComparison.Ordinal))
            .SetException(new JSException("el campo ya no está en el navegador"));
        var cut = await AbrirAsync();
        cut.WaitForAssertion(() => Focos().Should().ContainSingle(), Plazo);

        await LeerAsync(cut);
        cut.WaitForAssertion(() => Focos().Should().HaveCount(2), Plazo);
        cut.Find("[data-pieza=porteria-resultado]").GetAttribute("data-estado").Should().Be("verde");
        cut.Find("[data-accion=registrar-entrada]").Click();
        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=porteria-confirmacion]").Should().ContainSingle(), Plazo);
    }

    [Fact]
    public async Task Con_la_clave_ya_usada_lo_comprobado_se_olvida_para_obligar_a_leer_otra_vez()
    {
        _mediador.Registro = Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.ClaveYaUsada);
        var cut = await AbrirAsync();
        await LeerAsync(cut);
        cut.Find("[data-accion=registrar-entrada]").Click();

        cut.WaitForAssertion(() => cut.Find(".alerta-formulario").TextContent
            .Should().Contain("Vuelve a leer la credencial y repite el registro."), Plazo);
        cut.FindAll("[data-pieza=porteria-resultado]").Should().BeEmpty("repetir con la misma clave daría el mismo rechazo");
        cut.FindAll("[data-accion=registrar-entrada], [data-accion=registrar-salida]").Should().BeEmpty();
    }

    // Vencido y además falsificado, revocado o de otra serie llega como no válida: en ningún idioma se dice que esté caducado.
    [Theory]
    [InlineData("es-ES", "Credencial no válida", "Vuelve a leerla. Si se repite, consulta a coordinación.")]
    [InlineData("ca-ES", "Credencial no vàlida", "Torna-la a llegir. Si es repeteix, consulta-ho a coordinació.")]
    public async Task Una_credencial_no_valida_no_dice_en_ningun_idioma_que_este_caducada(
        string cultura, string veredicto, string descripcion)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultura);
            _mediador.Comprobacion = Result.Exito(ComprobacionCredencialDto.NoValida);
            var cut = await AbrirAsync();
            await LeerAsync(cut);

            var resultado = cut.Find("[data-pieza=porteria-resultado]");
            resultado.GetAttribute("data-estado").Should().Be("rojo");
            resultado.QuerySelector("h2")!.TextContent.Trim().Should().Be(veredicto);
            resultado.QuerySelector("p")!.TextContent.Should().Be(descripcion);
            resultado.TextContent.Should().NotContainEquivalentOf("caduca");
            cut.FindAll("[data-dato], [data-accion^=registrar-]").Should().BeEmpty();
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }
    // Verde, ámbar y rojo en los dos idiomas: el color, el veredicto y el rótulo del requisito de salud. En verde el backend no
    // manda requisitos pendientes; aquí se le pasa uno para medir que la página tampoco contradiría «Puede entrar» con él.
    [Theory]
    [InlineData("es-ES", ResultadoComprobacionCredencial.Autorizado, "verde", "Puede entrar", "Requisito pendiente, consulte a coordinación")]
    [InlineData("es-ES", ResultadoComprobacionCredencial.AutorizadoEnTolerancia, "ambar", "Puede entrar, con documentación en tolerancia", "Requisito pendiente, consulte a coordinación")]
    [InlineData("es-ES", ResultadoComprobacionCredencial.NoAutorizado, "rojo", "No puede entrar", "Acceso denegado, consulte a coordinación")]
    [InlineData("ca-ES", ResultadoComprobacionCredencial.Autorizado, "verde", "Pot entrar", "Requisit pendent, consulteu coordinació")]
    [InlineData("ca-ES", ResultadoComprobacionCredencial.AutorizadoEnTolerancia, "ambar", "Pot entrar, amb documentació en tolerància", "Requisit pendent, consulteu coordinació")]
    [InlineData("ca-ES", ResultadoComprobacionCredencial.NoAutorizado, "rojo", "No pot entrar", "Accés denegat, consulteu coordinació")]
    public async Task En_cada_idioma_el_color_el_veredicto_y_el_rotulo_del_requisito_de_salud_siguen_al_resultado(
        string cultura, ResultadoComprobacionCredencial resultado, string color, string veredicto, string rotulo)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultura);
            _mediador.Comprobacion = Result.Exito(Dto(resultado, [PendienteDeSaludConDatos]));
            var cut = await AbrirAsync();
            await LeerAsync(cut);

            var seccion = cut.Find("[data-pieza=porteria-resultado]");
            seccion.GetAttribute("data-estado").Should().Be(color);
            seccion.ClassList.Should().Contain($"porteria-{color}");
            cut.Find(".porteria-veredicto").TextContent.Trim().Should().Be(veredicto);
            var icono = Render<CaeManager.Web.Components.DesignSystem.Icono>(p => p
                .Add(i => i.Nombre, color switch { "verde" => "exito-circulo", "ambar" => "advertencia", _ => "error-circulo" })
                .Add(i => i.Tamano, CaeManager.Web.Components.DesignSystem.TamanoIcono.Grande));
            cut.Find(".porteria-veredicto svg").OuterHtml.Should().Be(icono.Find("svg").OuterHtml, "el resultado no depende solo del color");
            var linea = cut.Find("[data-pendiente=coordinacion]");
            linea.TextContent.Trim().Should().Be(rotulo);
            linea.Children.Should().BeEmpty();
            cut.Markup.Should().NotContain(Salud);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Theory]
    [InlineData("es-ES", "Reconocimiento médico", "Acceso denegado, consulte a coordinación")]
    [InlineData("ca-ES", "Reconeixement mèdic", "Accés denegat, consulteu coordinació")]
    public async Task El_reconocimiento_medico_que_falta_sale_con_su_rotulo_y_nada_mas(string cultura, string rotulo, string generico)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultura);
            // Con sujeto, estado y fecha que el servidor no manda: la página tampoco los pintaría.
            _mediador.Comprobacion = Result.Exito(Dto(ResultadoComprobacionCredencial.NoAutorizado,
                [PendienteDeSaludConDatos, PendienteDeSaludConDatos with { ConsulteACoordinacion = false, EsReconocimientoMedico = true }]));
            var cut = await AbrirAsync();
            await LeerAsync(cut);

            cut.FindAll("[data-pieza=porteria-pendientes] > li").Select(l => l.TextContent.Trim()).Should().Equal(generico, rotulo);
            var linea = cut.FindAll("[data-pieza=porteria-pendientes] > li")[^1];
            linea.Attributes.Select(a => $"{a.Name}={a.Value}").Where(a => !a.StartsWith("b-", StringComparison.Ordinal))
                .Should().Equal(["data-pendiente=requisito"], "ningún atributo dice que es distinto de los demás");
            linea.Children.Should().ContainSingle().Which.ClassName.Should().Be("porteria-pendiente-nombre");
            cut.Markup.Should().NotContain(Salud).And.NotContain("No acreditado")
                .And.NotContain(VencimientoSalud.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))
                .And.NotContain(VencimientoSalud.ToString("d", System.Globalization.CultureInfo.CurrentCulture));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    /// <summary>Deja correr en el despachador lo que quedó encolado tras soltar una petición retenida.</summary>
    private static async Task DejarTerminarAsync(IRenderedComponent<PorteriaCentro> cut)
    {
        for (var i = 0; i < 5; i++)
        {
            await Task.Delay(20);
            await cut.InvokeAsync(() => { });
        }
    }

    [Theory]
    [InlineData("cargar")]
    [InlineData("comprobar")]
    [InlineData("registrar")]
    public async Task Un_tiempo_de_espera_agotado_es_un_fallo_visible_y_no_un_cierre_de_la_pantalla(string donde)
    {
        _mediador.TiempoDeEsperaEn = donde switch
        {
            "cargar" => r => r is ObtenerMisCentrosDeControlAccesoQuery,
            "comprobar" => r => r is ComprobarCredencialQuery,
            _ => r => r is RegistrarEntradaCommand,
        };
        var cut = await AbrirAsync();
        if (donde == "cargar")
        {
            cut.WaitForAssertion(() => cut.Markup.Should().Contain("No se pudo abrir la portería"), Plazo);
            return;
        }

        await LeerAsync(cut);
        if (donde == "registrar")
            cut.Find("[data-accion=registrar-entrada]").Click();

        cut.WaitForAssertion(() => cut.Find(".alerta-formulario").TextContent.Should().Contain("No se pudo completar"), Plazo);
        if (donde == "comprobar")
            cut.Find("[data-pieza=porteria-codigo]").GetAttribute("value").Should().Be(CodigoLeido, "el código vuelve al campo");
        else
            cut.FindAll("[data-accion=registrar-entrada]").Should().ContainSingle("lo comprobado se conserva para repetir el registro");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_la_comprobacion_falla_el_codigo_vuelve_al_campo_salvo_que_ya_se_haya_leido_otro(bool otraLectura)
    {
        _mediador.Comprobacion = Result.Fallo<ComprobacionCredencialDto>(Error.Crear("Otro.Codigo", "Mensaje interno del backend"));
        var retenida = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.RetenerPrimeraComprobacion = retenida;
        var cut = await AbrirAsync();

        cut.Find("[data-pieza=porteria-codigo]").Input(CodigoLeido);
        var primera = cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        await EsperarEnviadasAsync(cut, () => Enviadas<ComprobarCredencialQuery>().Should().ContainSingle());
        if (otraLectura)
            cut.Find("[data-pieza=porteria-codigo]").Input(Siguiente);
        retenida.SetResult();
        await primera;

        cut.WaitForAssertion(() => cut.Find(".alerta-formulario").TextContent.Should().Contain("No se pudo completar"), Plazo);
        cut.Find("[data-pieza=porteria-codigo]").GetAttribute("value").Should().Be(otraLectura ? Siguiente : CodigoLeido,
            otraLectura ? "si mientras tanto se leyó otra credencial, manda la nueva" : "el código vuelve al campo para repetir");
        cut.Markup.Should().NotContain("Mensaje interno del backend");
    }

    [Fact]
    public void Mis_Centros_distingue_la_carga_y_el_error_del_vacio_y_reintenta_la_consulta()
    {
        var retenida = Retencion();
        _mediador.RetenerPrimeraCarga = retenida;
        var cut = Render<CaeManager.Web.Features.Inbound.ControlAcceso.Pages.MisCentrosControlAcceso>();

        cut.Find(".esqueleto-lista[aria-busy=true]");
        cut.Markup.Should().NotContain("Todavía no tienes ningún Centro asignado");
        Soltar(retenida, conExcepcion: true);

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("No se pudieron cargar tus Centros"), Plazo);
        cut.FindAll(".esqueleto-lista, [data-pieza=mis-centros]").Should().BeEmpty();
        cut.Markup.Should().NotContain("Todavía no tienes ningún Centro asignado");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Reintentar").Click();

        cut.WaitForAssertion(() => cut.Find($"[data-centro='{CentroId}'] a").TextContent.Should().Be("Planta Zaragoza Norte"), Plazo);
        Enviadas<ObtenerMisCentrosDeControlAccesoQuery>().Should().HaveCount(2);
        cut.Markup.Should().NotContain("No se pudieron cargar tus Centros");
    }

    [Fact]
    public void Mis_Centros_sin_asignaciones_muestra_el_vacio_sin_ofrecer_reintento()
    {
        _mediador.MisCentros = [];
        var cut = Render<CaeManager.Web.Features.Inbound.ControlAcceso.Pages.MisCentrosControlAcceso>();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Todavía no tienes ningún Centro asignado"), Plazo);
        cut.FindAll(".esqueleto-lista, [data-pieza=mis-centros]").Should().BeEmpty();
        cut.Markup.Should().NotContain("Reintentar").And.NotContain("No se pudieron cargar tus Centros");
    }

    [Fact]
    public void Mis_Centros_enlaza_cada_Centro_con_su_porteria()
    {
        var cut = Render<CaeManager.Web.Features.Inbound.ControlAcceso.Pages.MisCentrosControlAcceso>();
        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=mis-centros]").Should().ContainSingle(), Plazo);

        var enlace = cut.Find($"[data-centro='{CentroId}'] a");
        enlace.GetAttribute("href").Should().Be($"/inbound/porteria/{CentroId}");
        enlace.TextContent.Should().Be("Planta Zaragoza Norte");
    }

    [Fact]
    public async Task Un_reintento_tras_un_corte_repite_la_misma_clave_y_una_comprobacion_nueva_estrena_otra()
    {
        _mediador.FallosDeRedPendientes = 1;
        var cut = await AbrirAsync();
        await LeerAsync(cut);

        cut.Find("[data-accion=registrar-entrada]").Click();
        cut.WaitForAssertion(() => cut.Find(".alerta-formulario").TextContent.Should().Contain("No se pudo completar"), Plazo);
        cut.Find("[data-accion=registrar-entrada]").Click();
        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=porteria-confirmacion]").Should().ContainSingle(), Plazo);

        var claves = Enviadas<RegistrarEntradaCommand>().Select(c => c.ClaveIdempotencia).ToList();
        claves.Should().HaveCount(2);
        claves.Distinct().Should().ContainSingle("el backend devuelve lo ya registrado si el primero llegó a escribir");

        await LeerAsync(cut);
        cut.Find("[data-accion=registrar-entrada]").Click();
        await EsperarEnviadasAsync(cut, () => Enviadas<RegistrarEntradaCommand>().Should().HaveCount(3));
        Enviadas<RegistrarEntradaCommand>().Last().ClaveIdempotencia.Should().NotBe(claves[0]);
    }

    [Theory]
    [InlineData("RegistroAcceso.EntradaNoAutorizada", "No puede entrar: no se ha registrado la entrada.")]
    [InlineData("RegistroAcceso.CredencialNoValida", "La credencial no es válida: no se ha registrado nada.")]
    [InlineData("RegistroAcceso.ClaveYaUsada", "Vuelve a leer la credencial y repite el registro.")]
    [InlineData("Otro.Codigo", "No se pudo completar. Inténtalo de nuevo.")]
    public async Task Un_rechazo_del_registro_se_explica_con_el_texto_de_la_porteria_y_no_con_el_del_backend(string codigo, string texto)
    {
        _mediador.Registro = Result.Fallo<RegistroAccesoDto>(Error.Crear(codigo, "Mensaje interno del backend"));
        var cut = await AbrirAsync();
        await LeerAsync(cut);
        cut.Find("[data-accion=registrar-entrada]").Click();

        cut.WaitForAssertion(() => cut.Find(".alerta-formulario").TextContent.Should().Contain(texto), Plazo);
        cut.Markup.Should().NotContain("Mensaje interno del backend");
    }

    [Fact]
    public async Task Si_otro_puesto_cierra_la_entrada_despues_de_leer_la_salida_lo_explica_y_deja_de_ofrecerse()
    {
        _mediador.Comprobacion = Result.Exito(Dto(ResultadoComprobacionCredencial.Autorizado, dentroDesde: EntroEnUtc));
        _mediador.Registro = Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.SinEntradaAbierta);
        var cut = await AbrirAsync();
        await LeerAsync(cut);
        cut.Find("[data-accion=registrar-salida]").Click();

        cut.WaitForAssertion(() => cut.Find(".alerta-formulario").TextContent
            .Should().Contain("No consta una entrada abierta en este Centro"), Plazo);
        cut.FindAll("[data-accion=registrar-salida], [data-dato=dentro-desde]").Should().BeEmpty("el servidor manda sobre lo pintado");
        cut.FindAll("[data-accion=registrar-entrada]").Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_la_entrada_abierta_ya_no_es_la_comprobada_lo_dice_y_otro_Intro_ensena_la_actual(bool soloSalida)
    {
        _mediador.Comprobacion = Result.Exito(soloSalida
            ? ComprobacionCredencialDto.SoloSalidaDe("Lucía Ferrer Gil", "12345678Z", EntradaId)
            : Dto(ResultadoComprobacionCredencial.Autorizado, dentroDesde: EntroEnUtc));
        _mediador.Registro = Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.EntradaDistinta);
        var cut = await AbrirAsync();
        await LeerAsync(cut);
        cut.Find("[data-accion=registrar-salida]").Click();

        cut.WaitForAssertion(() => cut.Find(".alerta-formulario").TextContent
            .Should().Contain("ya no es la que está abierta: no se ha registrado la salida"), Plazo);
        cut.FindAll("[data-pieza=porteria-resultado]").Should().BeEmpty("la hora pintada es de la entrada anterior");
        cut.Find("[data-pieza=porteria-codigo]").GetAttribute("value").Should().Be(CodigoLeido);

        // Otro Intro, sin leer de nuevo: la salida siguiente es la de la entrada actual.
        var actual = Guid.NewGuid();
        _mediador.Comprobacion = Result.Exito(Dto(ResultadoComprobacionCredencial.Autorizado, dentroDesde: EntroEnUtc.AddHours(2)) with { EntradaAbiertaId = actual });
        _mediador.Registro = null;
        await cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        cut.WaitForAssertion(() => cut.Find("[data-accion=registrar-salida]"), Plazo);
        cut.Find("[data-accion=registrar-salida]").Click();
        cut.WaitForAssertion(() => cut.Find("[data-pieza=porteria-confirmacion]").TextContent
            .Should().Be("Salida de Lucía Ferrer Gil registrada."), Plazo);
        Enviadas<RegistrarSalidaCommand>().Select(c => c.EntradaId).Should().Equal(EntradaId, actual);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_la_entrada_ya_no_es_la_comprobada_el_aviso_no_manda_repetir_otra_credencial(bool otraLectura)
    {
        _mediador.Comprobacion = Result.Exito(Dto(ResultadoComprobacionCredencial.Autorizado, dentroDesde: EntroEnUtc));
        _mediador.Registro = Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.EntradaDistinta);
        var cut = await AbrirAsync();
        await LeerAsync(cut);
        var retenido = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.RetenerPrimerRegistro = retenido;
        var registro = cut.Find("[data-accion=registrar-salida]").ClickAsync(new MouseEventArgs());
        await EsperarEnviadasAsync(cut, () => Enviadas<RegistrarSalidaCommand>().Should().ContainSingle());

        // Mientras se espera la respuesta se lee otra credencial, o la misma otra vez.
        var leido = otraLectura ? Siguiente : CodigoLeido;
        cut.Find("[data-pieza=porteria-codigo]").Input(leido);
        await cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        retenido.SetResult();
        await registro;

        cut.WaitForAssertion(() => cut.Find(".alerta-formulario").TextContent.Trim().Should().Be(otraLectura
            ? "No se ha registrado la salida de Lucía Ferrer Gil: la entrada que comprobaste ya no es la que está abierta. Vuelve a leer su credencial."
            : "La entrada que comprobaste ya no es la que está abierta: no se ha registrado la salida. Pulsa Intro para comprobar otra vez la credencial."), Plazo);
        cut.Find("[data-pieza=porteria-codigo]").GetAttribute("value").Should().Be(leido, "la lectura que espera no se pisa");
        Enviadas<ComprobarCredencialQuery>().Should().ContainSingle("la lectura siguiente espera a otro Intro");
        Enviadas<RegistrarSalidaCommand>().Should().ContainSingle();
    }

    [Fact]
    public async Task Con_solo_salida_si_otro_puesto_ya_la_registro_deja_de_ofrecerse()
    {
        _mediador.Comprobacion = Result.Exito(ComprobacionCredencialDto.SoloSalidaDe("Lucía Ferrer Gil", "12345678Z", EntradaId));
        _mediador.Registro = Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.SinEntradaAbierta);
        var cut = await AbrirAsync();
        await LeerAsync(cut);
        cut.Find("[data-accion=registrar-salida]").Click();

        cut.WaitForAssertion(() => cut.Find(".alerta-formulario").TextContent
            .Should().Contain("No consta una entrada abierta en este Centro"), Plazo);
        cut.FindAll("[data-pieza=porteria-resultado], [data-accion=registrar-salida]").Should().BeEmpty();
    }

    [Fact]
    public async Task Si_otro_puesto_cierra_la_entrada_en_un_Centro_de_baja_la_salida_deja_de_ofrecerse_y_el_aviso_queda()
    {
        _mediador.MisCentros = [new(CentroId, "Planta Zaragoza Norte") { SoloSalida = true }];
        _mediador.Comprobacion = Result.Exito(ComprobacionCredencialDto.SoloSalidaDe("Lucía Ferrer Gil", "12345678Z", EntradaId));
        _mediador.Registro = Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.SinEntradaAbierta);
        var cut = await AbrirAsync();
        await LeerAsync(cut);
        cut.Find("[data-accion=registrar-salida]").Click();

        cut.WaitForAssertion(() => cut.Find(".alerta-formulario").TextContent
            .Should().Contain("No consta una entrada abierta en este Centro"), Plazo);
        cut.FindAll("[data-accion=registrar-salida], [data-accion=registrar-entrada]").Should().BeEmpty();
        cut.Markup.Should().NotContain("Lucía Ferrer Gil", "sin salida que confirmar no queda a la vista de quién era");
        cut.FindAll("[data-pieza=porteria-codigo]").Should().ContainSingle("se puede leer otra credencial");
        Enviadas<RegistrarSalidaCommand>().Should().ContainSingle();
    }

    [Fact]
    public async Task Un_Centro_que_no_le_asignaron_no_se_ofrece_y_muestra_el_estado_de_no_asignado()
    {
        var cut = await AbrirAsync(OtroCentroId);

        cut.FindAll("[data-pieza=porteria-no-asignado]").Should().ContainSingle();
        cut.Markup.Should().Contain("Este Centro no está entre los tuyos");
        cut.FindAll("[data-pieza=porteria-codigo]").Should().BeEmpty("sin Centro asignado no hay lectura");
        Enviadas<ComprobarCredencialQuery>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_el_backend_deniega_el_Centro_la_pagina_muestra_el_error_controlado(bool alRegistrar)
    {
        var cut = await AbrirAsync();
        if (alRegistrar)
        {
            await LeerAsync(cut);
            _mediador.Registro = Result.Fallo<RegistroAccesoDto>(AutorizacionInboundErrores.SinCapacidad);
            cut.Find("[data-accion=registrar-entrada]").Click();
        }
        else
        {
            _mediador.Comprobacion = Result.Fallo<ComprobacionCredencialDto>(AutorizacionInboundErrores.SinCapacidad);
            cut.Find("[data-pieza=porteria-codigo]").Input(CodigoLeido);
            await cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        }

        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=porteria-no-asignado]").Should().ContainSingle(), Plazo);
        cut.FindAll("[data-pieza=porteria-resultado]").Should().BeEmpty();
        cut.Markup.Should().NotContain(AutorizacionInboundErrores.SinCapacidad.Mensaje);
    }

    [Fact]
    public async Task La_ruta_de_la_porteria_no_concede_la_camara()
    {
        // D-5, opción c: en el piloto, lector USB y código manual. La portería sale con la misma Permissions-Policy que el resto.
        var servicios = new ServiceCollection().AddLogging().BuildServiceProvider();
        var app = new ApplicationBuilder(servicios);
        app.UseCabecerasSeguridad();
        app.Run(contexto => contexto.Response.WriteAsync("portería"));
        var contexto = new DefaultHttpContext { RequestServices = servicios };
        contexto.Request.Path = $"/inbound/porteria/{CentroId}";
        contexto.Response.Body = new MemoryStream();

        await app.Build()(contexto);

        contexto.Response.Headers["Permissions-Policy"].ToString().Should().Be("camera=(), microphone=(), geolocation=(), payment=()");
    }
}
