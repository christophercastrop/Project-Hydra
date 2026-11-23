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
using CaeManager.Web.Features.Inbound.AccesoFisico.Pages;
using CaeManager.Web.Services;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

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

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            Peticiones.Add(request);
            if (TiempoDeEsperaEn is { } agota && agota(request))
            {
                TiempoDeEsperaEn = null;
                throw new TaskCanceledException("tiempo de espera agotado simulado");
            }
            if (request is ObtenerMisCentrosDeControlAccesoQuery && RetenerPrimeraCarga is { } cargaRetenida)
            {
                RetenerPrimeraCarga = null;
                await cargaRetenida.Task;
            }
            if (request is ComprobarCredencialQuery && RetenerPrimeraComprobacion is { } retenida)
            {
                RetenerPrimeraComprobacion = null;
                await retenida.Task;
            }
            if (request is RegistrarEntradaCommand or RegistrarSalidaCommand && RetenerPrimerRegistro is { } registroRetenido)
            {
                RetenerPrimerRegistro = null;
                await registroRetenido.Task;
            }
            if (request is RegistrarEntradaCommand or RegistrarSalidaCommand && FallosDeRedPendientes > 0)
            {
                FallosDeRedPendientes--;
                throw new HttpRequestException("corte de red simulado");
            }

            return (TResponse)(request switch
            {
                ObtenerMisCentrosDeControlAccesoQuery => (object)MisCentros,
                ComprobarCredencialQuery => Comprobacion,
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

    /// <summary>La proyección de portería tal como la arma <c>ComprobarCredencialQueryHandler</c> para el rol «Control de acceso».</summary>
    private static ComprobacionCredencialDto Dto(
        ResultadoComprobacionCredencial resultado, IReadOnlyList<RequisitoPendienteDto>? pendientes = null,
        Guid? trabajadorId = null, Guid? contratoId = null) =>
        new(resultado, false, "Lucía Ferrer Gil", "***4567**", Guid.NewGuid(), "Montajes Moncayo S.L.", new DateOnly(2026, 12, 31),
            pendientes ?? [], trabajadorId, contratoId);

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

    [Fact]
    public async Task Verde_muestra_puede_entrar_con_los_datos_de_porteria_y_ofrece_entrada_y_salida()
    {
        var cut = await AbrirAsync();
        await LeerAsync(cut);

        var resultado = cut.Find("[data-pieza=porteria-resultado]");
        resultado.GetAttribute("data-estado").Should().Be("verde");
        resultado.ClassList.Should().Contain("porteria-verde");
        resultado.TextContent.Should().Contain("Puede entrar").And.Contain("Lucía Ferrer Gil").And.Contain("***4567**")
            .And.Contain("Montajes Moncayo S.L.");
        cut.FindAll("[data-accion=registrar-entrada]").Should().ContainSingle();
        cut.FindAll("[data-accion=registrar-salida]").Should().ContainSingle();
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

    [Fact]
    public async Task Rojo_no_ofrece_la_entrada_y_del_requisito_de_salud_solo_dice_que_consulte_a_coordinacion()
    {
        _mediador.Comprobacion = Result.Exito(Dto(ResultadoComprobacionCredencial.NoAutorizado,
            [Pendiente("Formación en trabajos en altura", EstadoRequisitoPendiente.Vencido, new DateOnly(2026, 10, 1)), PendienteDeSaludConDatos]));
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
    public async Task El_requisito_de_salud_lleva_el_rotulo_de_D1_segun_el_veredicto_sin_nombre_estado_ni_fecha(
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
            .And.Contain(new DateOnly(2026, 10, 1).ToString("d", System.Globalization.CultureInfo.CurrentCulture));

        var markup = cut.Markup;
        markup.Should().NotContain(Salud).And.NotContain("médic").And.NotContain("No acreditado")
            .And.NotContain(VencimientoSalud.ToString("d", System.Globalization.CultureInfo.CurrentCulture))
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
             Pendiente("Carné de carretillero", EstadoRequisitoPendiente.SinFechaDeVencimiento),
             Pendiente(Salud, EstadoRequisitoPendiente.NoAcreditado) with { Requisito = null, Estado = null, ConsulteACoordinacion = true }],
            trabajadorId: TrabajadorId, contratoId: ContratoId));
        var cut = await AbrirAsync();
        await LeerAsync(cut);

        var markup = cut.Markup;
        markup.Should().Contain("Sin documento validado").And.Contain("Rechazado").And.Contain("Sin fecha de vencimiento");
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
        cut.WaitForAssertion(() => Enviadas<ComprobarCredencialQuery>().Should().ContainSingle()
            .Which.Should().Be(new ComprobarCredencialQuery(CodigoLeido, CentroId)), Plazo);
        cut.WaitForAssertion(() => cut.Find("[data-pieza=porteria-codigo]").GetAttribute("value").Should().BeEmpty(
            "el campo queda limpio para la credencial siguiente"), Plazo);
    }

    [Fact]
    public async Task El_boton_Comprobar_credencial_comprueba_lo_escrito_a_mano()
    {
        var cut = await AbrirAsync();
        cut.Find("[data-pieza=porteria-codigo]").Input("  " + CodigoLeido + " ");
        cut.Find("[data-accion=comprobar]").Click();

        cut.WaitForAssertion(() => Enviadas<ComprobarCredencialQuery>().Should().ContainSingle()
            .Which.Token.Should().Be(CodigoLeido), Plazo);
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
        _mediador.Comprobacion = Result.Exito(Dto(ResultadoComprobacionCredencial.NoAutorizado));
        var cut = await AbrirAsync();
        await LeerAsync(cut);
        cut.Find("[data-accion=registrar-salida]").Click();

        cut.WaitForAssertion(() => cut.Find("[data-pieza=porteria-confirmacion]").TextContent
            .Should().Be("Salida de Lucía Ferrer Gil registrada."), Plazo);
        var comando = Enviadas<RegistrarSalidaCommand>().Should().ContainSingle().Which;
        comando.CentroId.Should().Be(CentroId);
        comando.Token.Should().Be(CodigoLeido);
        comando.Medio.Should().Be(MedioRegistroAcceso.PorteriaWeb);
        Enviadas<RegistrarEntradaCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task En_una_misma_comprobacion_la_entrada_y_la_salida_llevan_claves_distintas()
    {
        // Una entrada que llegó a escribirse pero volvió con un corte, seguida de «Registrar salida»: con la misma clave, el
        // backend respondería ClaveYaUsada a la salida para siempre, porque el tipo es distinto.
        _mediador.FallosDeRedPendientes = 1;
        var cut = await AbrirAsync();
        await LeerAsync(cut);

        cut.Find("[data-accion=registrar-entrada]").Click();
        cut.WaitForAssertion(() => cut.Find(".alerta-formulario").TextContent.Should().Contain("No se pudo completar"), Plazo);
        cut.Find("[data-accion=registrar-salida]").Click();
        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=porteria-confirmacion]").Should().ContainSingle(), Plazo);

        var entrada = Enviadas<RegistrarEntradaCommand>().Should().ContainSingle().Which;
        var salida = Enviadas<RegistrarSalidaCommand>().Should().ContainSingle().Which;
        salida.ClaveIdempotencia.Should().NotBe(entrada.ClaveIdempotencia);
    }

    [Fact]
    public async Task Una_lectura_con_otra_comprobacion_en_vuelo_no_se_pierde_y_se_comprueba_al_terminar()
    {
        const string Siguiente = "TALVEG-QR-PRUEBA-0002";
        var retenida = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.RetenerPrimeraComprobacion = retenida;
        var cut = await AbrirAsync();

        cut.Find("[data-pieza=porteria-codigo]").Input(CodigoLeido);
        var primera = cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        cut.WaitForAssertion(() => Enviadas<ComprobarCredencialQuery>().Should().ContainSingle(), Plazo);
        cut.WaitForAssertion(() => cut.Find("[data-pieza=porteria-codigo]").GetAttribute("value").Should().BeEmpty(
            "un lector USB escribe detrás de lo que haya: la lectura se consume antes de esperar la respuesta"), Plazo);

        // Cola en el torno: la credencial siguiente se lee antes de que vuelva la respuesta de la primera, en el campo ya vacío.
        cut.Find("[data-pieza=porteria-codigo]").Input(Siguiente);
        await cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        Enviadas<ComprobarCredencialQuery>().Should().ContainSingle("la segunda espera a que termine la primera");

        retenida.SetResult();
        await primera;
        cut.WaitForAssertion(() => Enviadas<ComprobarCredencialQuery>().Select(q => q.Token).Should().Equal(CodigoLeido, Siguiente), Plazo);
        cut.WaitForAssertion(() => cut.Find("[data-pieza=porteria-codigo]").GetAttribute("value").Should().BeEmpty(), Plazo);

        cut.Find("[data-accion=registrar-entrada]").Click();
        cut.WaitForAssertion(() => Enviadas<RegistrarEntradaCommand>().Should().ContainSingle()
            .Which.Token.Should().Be(Siguiente, "lo que se registra es la última credencial leída"), Plazo);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_lectura_con_un_registro_en_vuelo_no_tapa_el_resultado_del_registro(bool registroFalla)
    {
        const string Siguiente = "TALVEG-QR-PRUEBA-0002";
        var cut = await AbrirAsync();
        await LeerAsync(cut);

        var retenido = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.RetenerPrimerRegistro = retenido;
        if (registroFalla)
            _mediador.Registro = Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.EntradaNoAutorizada);
        var registro = cut.Find("[data-accion=registrar-entrada]").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Enviadas<RegistrarEntradaCommand>().Should().ContainSingle(), Plazo);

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
            cut.WaitForAssertion(() => Enviadas<ComprobarCredencialQuery>().Select(q => q.Token).Should().Equal(CodigoLeido, Siguiente), Plazo);
            cut.WaitForAssertion(() => cut.FindAll("[data-pieza=porteria-resultado]").Should().ContainSingle(), Plazo);
            cut.Find("[data-pieza=porteria-confirmacion]").TextContent.Should().Be("Entrada de Lucía Ferrer Gil registrada.",
                "la comprobación encadenada no borra la confirmación del registro anterior");
        }
    }

    [Theory]
    [InlineData(ResultadoComprobacionCredencial.NoAutorizado)]
    [InlineData(ResultadoComprobacionCredencial.CredencialNoValida)]
    public async Task Una_lectura_en_cola_no_tapa_un_veredicto_rojo_y_espera_en_el_campo_a_otro_Intro(ResultadoComprobacionCredencial rojo)
    {
        const string Siguiente = "TALVEG-QR-PRUEBA-0002";
        _mediador.Comprobacion = Result.Exito(rojo == ResultadoComprobacionCredencial.CredencialNoValida
            ? ComprobacionCredencialDto.NoValida
            : Dto(rojo));
        var retenida = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.RetenerPrimeraComprobacion = retenida;
        var cut = await AbrirAsync();

        cut.Find("[data-pieza=porteria-codigo]").Input(CodigoLeido);
        var primera = cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        cut.WaitForAssertion(() => Enviadas<ComprobarCredencialQuery>().Should().ContainSingle(), Plazo);
        cut.Find("[data-pieza=porteria-codigo]").Input(Siguiente);
        await cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        retenida.SetResult();
        await primera;

        cut.WaitForAssertion(() => cut.Find("[data-pieza=porteria-resultado]").GetAttribute("data-estado").Should().Be("rojo"), Plazo);
        Enviadas<ComprobarCredencialQuery>().Should().ContainSingle("tras un veredicto rojo no se encadena la lectura siguiente");
        cut.Find("[data-pieza=porteria-codigo]").GetAttribute("value").Should().Be(Siguiente);

        await cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        cut.WaitForAssertion(() => Enviadas<ComprobarCredencialQuery>().Select(q => q.Token).Should().Equal(CodigoLeido, Siguiente), Plazo);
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
        await cut.InvokeAsync(() => (Task)manejador!.Invoke(cut.Instance, null)!);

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
        cut.FindAll("[data-pieza=porteria-resultado]").Should().ContainSingle();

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

    [Fact]
    public async Task Lo_que_vuelve_de_una_comprobacion_del_Centro_anterior_no_se_pinta_en_el_nuevo()
    {
        _mediador.MisCentros = [new(CentroId, "Planta Zaragoza Norte"), new(OtroCentroId, "Planta Huesca Sur")];
        var retenida = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.RetenerPrimeraComprobacion = retenida;
        var cut = await AbrirAsync();

        cut.Find("[data-pieza=porteria-codigo]").Input(CodigoLeido);
        var primera = cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        cut.WaitForAssertion(() => Enviadas<ComprobarCredencialQuery>().Should().ContainSingle(), Plazo);
        cut.Render(p => p.Add(c => c.CentroId, OtroCentroId));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Planta Huesca Sur"), Plazo);

        retenida.SetResult();
        await primera;

        cut.FindAll("[data-pieza=porteria-resultado]").Should().BeEmpty("la respuesta era del Centro anterior");
        cut.FindAll("[data-accion=registrar-entrada], [data-accion=registrar-salida]").Should().BeEmpty();
    }

    [Fact]
    public async Task Una_carga_del_Centro_anterior_que_vuelve_tarde_no_pisa_el_Centro_nuevo()
    {
        _mediador.MisCentros = [new(CentroId, "Planta Zaragoza Norte"), new(OtroCentroId, "Planta Huesca Sur")];
        var retenida = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.RetenerPrimeraCarga = retenida;
        var cut = Render<PorteriaCentro>(p => p.Add(c => c.CentroId, CentroId));
        cut.WaitForAssertion(() => Enviadas<ObtenerMisCentrosDeControlAccesoQuery>().Should().ContainSingle(), Plazo);

        cut.Render(p => p.Add(c => c.CentroId, OtroCentroId));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Planta Huesca Sur"), Plazo);
        retenida.SetResult();
        await DejarTerminarAsync(cut);

        cut.Markup.Should().Contain("Planta Huesca Sur").And.NotContain("Planta Zaragoza Norte",
            "la carga del Centro anterior se descarta");
        await LeerAsync(cut);
        Enviadas<ComprobarCredencialQuery>().Should().ContainSingle().Which.CentroId.Should().Be(OtroCentroId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_registro_del_Centro_anterior_que_vuelve_tarde_no_se_pinta_en_el_nuevo(bool sinCapacidad)
    {
        _mediador.MisCentros = [new(CentroId, "Planta Zaragoza Norte"), new(OtroCentroId, "Planta Huesca Sur")];
        var cut = await AbrirAsync();
        await LeerAsync(cut);
        var retenido = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.RetenerPrimerRegistro = retenido;
        if (sinCapacidad)
            _mediador.Registro = Result.Fallo<RegistroAccesoDto>(AutorizacionInboundErrores.SinCapacidad);
        var registro = cut.Find("[data-accion=registrar-entrada]").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Enviadas<RegistrarEntradaCommand>().Should().ContainSingle(), Plazo);

        cut.Render(p => p.Add(c => c.CentroId, OtroCentroId));
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Planta Huesca Sur"), Plazo);
        retenido.SetResult();
        await registro;
        await DejarTerminarAsync(cut);

        cut.FindAll("[data-pieza=porteria-no-asignado]").Should().BeEmpty("el Centro nuevo sí está asignado");
        cut.FindAll("[data-pieza=porteria-confirmacion]").Should().BeEmpty("la confirmación era del Centro anterior");
        cut.Markup.Should().NotContain("Lucía Ferrer Gil");
        cut.FindAll("[data-pieza=porteria-codigo]").Should().ContainSingle();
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

    [Theory]
    [InlineData(ResultadoComprobacionCredencial.NoAutorizado, "Accés denegat, consulteu coordinació")]
    [InlineData(ResultadoComprobacionCredencial.AutorizadoEnTolerancia, "Requisit pendent, consulteu coordinació")]
    public async Task En_catalan_el_requisito_de_salud_lleva_el_rotulo_de_D1_segun_el_veredicto(
        ResultadoComprobacionCredencial resultado, string rotulo)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("ca-ES");
            _mediador.Comprobacion = Result.Exito(Dto(resultado, [PendienteDeSaludConDatos]));
            var cut = await AbrirAsync();
            await LeerAsync(cut);

            cut.Find("[data-pendiente=coordinacion]").TextContent.Trim().Should().Be(rotulo);
            cut.Markup.Should().NotContain(Salud);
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
        const string Siguiente = "TALVEG-QR-PRUEBA-0002";
        _mediador.Comprobacion = Result.Fallo<ComprobacionCredencialDto>(Error.Crear("Otro.Codigo", "Mensaje interno del backend"));
        var retenida = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.RetenerPrimeraComprobacion = retenida;
        var cut = await AbrirAsync();

        cut.Find("[data-pieza=porteria-codigo]").Input(CodigoLeido);
        var primera = cut.Find("[data-pieza=porteria-codigo]").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        cut.WaitForAssertion(() => Enviadas<ComprobarCredencialQuery>().Should().ContainSingle(), Plazo);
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
        cut.WaitForAssertion(() => Enviadas<RegistrarEntradaCommand>().Should().HaveCount(3), Plazo);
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
    public async Task Sin_entrada_abierta_la_salida_lo_explica()
    {
        _mediador.Registro = Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.SinEntradaAbierta);
        var cut = await AbrirAsync();
        await LeerAsync(cut);
        cut.Find("[data-accion=registrar-salida]").Click();

        cut.WaitForAssertion(() => cut.Find(".alerta-formulario").TextContent
            .Should().Contain("No consta una entrada abierta en este Centro"), Plazo);
    }

    [Fact]
    public async Task Un_Centro_que_no_le_asignaron_no_se_ofrece_y_muestra_el_estado_de_no_asignado()
    {
        var cut = await AbrirAsync(OtroCentroId);

        cut.FindAll("[data-pieza=porteria-no-asignado]").Should().ContainSingle();
        cut.Markup.Should().Contain("Este Centro no está entre tus Centros");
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
