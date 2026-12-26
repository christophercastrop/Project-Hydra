using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Domain.Common;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CaeManager.Application.Tests.Common;

public class LoggingBehaviorTests
{
    private record FalsoCommand(string Dni) : ICommand;
    private record FalsaQuery : IRequest<string>;

    private static readonly Guid TenantId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid UsuarioId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    [Fact]
    public async Task Registra_el_command_su_duracion_y_su_resultado()
    {
        var fabrica = new FabricaLoggerFalsa();
        var behavior = Construir<FalsoCommand, Result>(fabrica);

        await behavior.Handle(new FalsoCommand("12345678Z"), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        var evento = fabrica.Logger.Eventos.Should().ContainSingle().Subject;
        evento.Nivel.Should().Be(LogLevel.Information);
        evento.Mensaje.Should().Contain("FalsoCommand").And.Contain("DuracionMs");
    }

    [Fact]
    public async Task Un_result_fallido_se_registra_como_aviso_con_su_codigo()
    {
        var fabrica = new FabricaLoggerFalsa();
        var behavior = Construir<FalsoCommand, Result>(fabrica);
        var error = Error.Crear("Autorizacion.SoloLectura", "Tu rol no permite escribir.");

        await behavior.Handle(
            new FalsoCommand("12345678Z"), _ => Task.FromResult(Result.Fallo(error)), CancellationToken.None);

        var evento = fabrica.Logger.Eventos.Should().ContainSingle().Subject;
        evento.Nivel.Should().Be(LogLevel.Warning);
        evento.Propiedades["CodigoError"].Should().Be("Autorizacion.SoloLectura");
    }

    [Fact]
    public async Task Nunca_registra_el_contenido_del_request()
    {
        // El DNI del record no puede acabar en ningún log: sería un
        // tratamiento de datos personales fuera del inventario de
        // Project-Hydra-Negocio/tecnico/RGPD-TRATAMIENTO-DATOS.md, con su retención y sus derechos.
        var fabrica = new FabricaLoggerFalsa();
        var behavior = Construir<FalsoCommand, Result>(fabrica);

        await behavior.Handle(new FalsoCommand("12345678Z"), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        fabrica.Logger.Eventos.Should().OnlyContain(e => !e.Mensaje.Contains("12345678Z"));
    }

    [Fact]
    public async Task Correlaciona_cada_evento_con_tenant_y_usuario()
    {
        var fabrica = new FabricaLoggerFalsa();
        var behavior = Construir<FalsoCommand, Result>(fabrica);

        await behavior.Handle(new FalsoCommand("12345678Z"), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        var ambito = fabrica.Logger.Ambitos.Should().ContainSingle().Subject;
        ambito["TenantId"].Should().Be(TenantId);
        ambito["UsuarioId"].Should().Be(UsuarioId);
        // Sin Delegated Workspace en juego (origen == actual) no se añade
        // ruido: la propiedad solo aparece cuando difieren.
        ambito.Should().NotContainKey("TenantOrigenId");
    }

    [Fact]
    public async Task Marca_el_Delegated_Workspace_cuando_el_tenant_de_origen_difiere()
    {
        var fabrica = new FabricaLoggerFalsa();
        var tenantOrigen = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var behavior = new LoggingBehavior<FalsoCommand, Result>(
            fabrica, new CurrentUserServiceFalso(UsuarioId, "GestorCae", tenantOrigen), new TenantActualFalso(TenantId),
            new VentanaSaludOperativa(new AlertaOperativaFalsa()));

        await behavior.Handle(new FalsoCommand("12345678Z"), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        fabrica.Logger.Ambitos.Should().ContainSingle()
            .Which.Should().Contain(new KeyValuePair<string, object?>("TenantOrigenId", tenantOrigen));
    }

    private static readonly Guid SesionPrivilegiadaId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    [Fact]
    public async Task Marca_la_Sesion_Privilegiada_seleccionada_en_el_ambito()
    {
        // Plano 3: el Actor de Plataforma TALVEG que opera un Tenant ajeno bajo una Sesión Privilegiada tiene que
        // distinguirse en el log de un acceso normal o por Asignación de Operación (plano 2), con el mismo criterio
        // que la auditoría duradera.
        var fabrica = new FabricaLoggerFalsa();
        var behavior = Construir<FalsoCommand, Result>(fabrica, new SeleccionFalsa(sesionPrivilegiadaId: SesionPrivilegiadaId));

        await behavior.Handle(new FalsoCommand("12345678Z"), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        var ambito = fabrica.Logger.Ambitos.Should().ContainSingle().Subject;
        ambito["SesionPrivilegiadaId"].Should().Be(SesionPrivilegiadaId);
        ambito["ViaAcceso"].Should().Be("SesionPrivilegiada");
        // El actor real sigue siendo el usuario de la petición: ninguna sesión simula a otro.
        ambito["UsuarioId"].Should().Be(UsuarioId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sin_Sesion_Privilegiada_el_ambito_no_lleva_su_marca(bool porOperacionDelegada)
    {
        // Sin selección (el null que el contenedor pasa cuando no está registrada, ver el test siguiente) o con una
        // selección por Asignación de Operación (plano 2), no hay Sesión Privilegiada que marcar.
        var fabrica = new FabricaLoggerFalsa();
        var seleccion = porOperacionDelegada ? new SeleccionFalsa(asignacionOperacionId: Guid.NewGuid()) : null;
        var behavior = Construir<FalsoCommand, Result>(fabrica, seleccion);

        await behavior.Handle(new FalsoCommand("12345678Z"), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        var ambito = fabrica.Logger.Ambitos.Should().ContainSingle().Subject;
        ambito.Should().NotContainKey("SesionPrivilegiadaId").And.NotContainKey("ViaAcceso");
    }

    [Fact]
    public async Task Un_contenedor_de_solo_Application_construye_el_behavior_sin_la_seleccion_registrada()
    {
        // Los arneses de integración componen AddApplication() sin Web y no registran IClienteActivoSeleccionado:
        // el behavior se construye para toda petición, así que la selección tiene que ser opcional para el
        // contenedor. Se usa el registro real de AddApplication() (por tipo, genérico abierto) y se quitan los demás
        // behaviors, que piden lo que estos arneses sí registran.
        var deApplication = new ServiceCollection().AddApplication();
        IServiceCollection servicios = new ServiceCollection();
        foreach (var descriptor in deApplication.Where(d =>
                     d.ServiceType != typeof(IPipelineBehavior<,>) || d.ImplementationType == typeof(LoggingBehavior<,>)))
            servicios.Add(descriptor);
        var fabrica = new FabricaLoggerFalsa();
        servicios.AddSingleton<ILoggerFactory>(fabrica);
        servicios.AddSingleton<ICurrentUserService>(new CurrentUserServiceFalso(UsuarioId, "GestorCae", TenantId));
        servicios.AddSingleton<ITenantActual>(new TenantActualFalso(TenantId));
        await using var proveedor = servicios.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var ambitoDi = proveedor.CreateScope();

        var behavior = ambitoDi.ServiceProvider.GetServices<IPipelineBehavior<FalsoCommand, Result>>()
            .Should().ContainSingle().Which.Should().BeOfType<LoggingBehavior<FalsoCommand, Result>>().Subject;
        await behavior.Handle(new FalsoCommand("12345678Z"), _ => Task.FromResult(Result.Exito()), CancellationToken.None);

        fabrica.Logger.Ambitos.Should().ContainSingle()
            .Which.Should().NotContainKey("SesionPrivilegiadaId").And.NotContainKey("ViaAcceso");
    }

    // Requests propios para que el oyente de actividades, que es global, no recoja spans de otros tests.
    private record RequestBajoSesionPrivilegiada : ICommand;
    private record RequestSinSesionPrivilegiada : ICommand;
    private record RequestQueLanza : ICommand;

    private static async Task<List<System.Diagnostics.Activity>> CapturarSpansAsync<TRequest>(
        Func<LoggingBehavior<TRequest, Result>, Task> acto, IClienteActivoSeleccionado? seleccion)
        where TRequest : notnull
    {
        var spans = new List<System.Diagnostics.Activity>();
        using var oyente = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = origen => origen.Name == Observabilidad.NombreOrigen,
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllData,
            ActivityStopped = actividad =>
            {
                if (actividad.OperationName == typeof(TRequest).Name) lock (spans) spans.Add(actividad);
            },
        };
        System.Diagnostics.ActivitySource.AddActivityListener(oyente);

        try { await acto(Construir<TRequest, Result>(new FabricaLoggerFalsa(), seleccion)); }
        catch (Exception) { /* la propagación ya la fijan otros tests; aquí solo se mira el span */ }
        return spans;
    }

    [Fact]
    public async Task El_span_lleva_la_Sesion_Privilegiada_y_la_via_de_acceso()
    {
        var spans = await CapturarSpansAsync<RequestBajoSesionPrivilegiada>(
            b => b.Handle(new RequestBajoSesionPrivilegiada(), _ => Task.FromResult(Result.Exito()), CancellationToken.None),
            new SeleccionFalsa(sesionPrivilegiadaId: SesionPrivilegiadaId));

        var span = spans.Should().ContainSingle().Subject;
        span.GetTagItem("SesionPrivilegiadaId").Should().Be(SesionPrivilegiadaId.ToString());
        span.GetTagItem("ViaAcceso").Should().Be("SesionPrivilegiada");
    }

    [Fact]
    public async Task Sin_Sesion_Privilegiada_el_span_no_lleva_su_marca()
    {
        var spans = await CapturarSpansAsync<RequestSinSesionPrivilegiada>(
            b => b.Handle(new RequestSinSesionPrivilegiada(), _ => Task.FromResult(Result.Exito()), CancellationToken.None),
            new SeleccionFalsa());

        var span = spans.Should().ContainSingle().Subject;
        span.GetTagItem("SesionPrivilegiadaId").Should().BeNull();
        span.GetTagItem("ViaAcceso").Should().BeNull();
    }

    [Fact]
    public async Task El_estado_de_error_del_span_no_lleva_el_mensaje_de_la_excepcion()
    {
        // Un mensaje de excepción puede llevar datos personales; el span se queda con el tipo.
        var spans = await CapturarSpansAsync<RequestQueLanza>(
            b => b.Handle(new RequestQueLanza(), _ => throw new InvalidOperationException("dato-personal-12345678Z"), CancellationToken.None),
            seleccion: null);

        var span = spans.Should().ContainSingle().Subject;
        span.Status.Should().Be(System.Diagnostics.ActivityStatusCode.Error);
        span.StatusDescription.Should().Be(nameof(InvalidOperationException)).And.NotContain("12345678Z");
    }

    [Fact]
    public async Task Una_query_rapida_no_ensucia_el_log_a_nivel_Information()
    {
        var fabrica = new FabricaLoggerFalsa();
        var behavior = new LoggingBehavior<FalsaQuery, string>(
            fabrica, new CurrentUserServiceFalso(UsuarioId, "Consulta", TenantId), new TenantActualFalso(TenantId),
            new VentanaSaludOperativa(new AlertaOperativaFalsa()));

        await behavior.Handle(new FalsaQuery(), _ => Task.FromResult("ok"), CancellationToken.None);

        fabrica.Logger.Eventos.Should().ContainSingle().Which.Nivel.Should().Be(LogLevel.Debug);
    }

    [Fact]
    public async Task Una_excepcion_se_registra_como_error_y_se_deja_subir()
    {
        var fabrica = new FabricaLoggerFalsa();
        var behavior = Construir<FalsoCommand, Result>(fabrica);

        var acto = async () => await behavior.Handle(
            new FalsoCommand("12345678Z"),
            _ => throw new InvalidOperationException("valor-del-mensaje", new TimeoutException("valor-de-la-causa")),
            CancellationToken.None);

        await acto.Should().ThrowAsync<InvalidOperationException>();
        var evento = fabrica.Logger.Eventos.Should().ContainSingle().Subject;
        evento.Nivel.Should().Be(LogLevel.Error);
        evento.Excepcion.Should().BeNull("el registro lleva el diagnóstico, no la excepción con su mensaje");
        evento.Mensaje.Should().Contain(nameof(InvalidOperationException)).And.Contain(nameof(TimeoutException))
            .And.Contain(nameof(Una_excepcion_se_registra_como_error_y_se_deja_subir), "la pila sigue sirviendo para diagnosticar")
            .And.NotContain("valor-del-mensaje").And.NotContain("valor-de-la-causa");
    }

    [Fact]
    public async Task Pedir_credenciales_sin_2FA_se_registra_como_aviso_con_codigo_y_se_deja_subir()
    {
        // P1-I1: es una denegación esperada, no un fallo del sistema; como
        // error llenaría Sentry cada vez que alguien sin 2FA pulsa «Copiar».
        var fabrica = new FabricaLoggerFalsa();
        var behavior = Construir<FalsaQuery, string>(fabrica);

        var acto = async () => await behavior.Handle(
            new FalsaQuery(),
            _ => throw new SegundoFactorRequeridoParaCredencialesException(),
            CancellationToken.None);

        await acto.Should().ThrowAsync<SegundoFactorRequeridoParaCredencialesException>();
        var evento = fabrica.Logger.Eventos.Should().ContainSingle().Subject;
        evento.Nivel.Should().Be(LogLevel.Warning);
        evento.Excepcion.Should().BeNull();
        evento.Mensaje.Should().Contain("Credenciales.SegundoFactorRequerido");
    }

    [Fact]
    public async Task Un_archivo_rechazado_se_registra_como_aviso_sin_pila_ni_mensaje()
    {
        // ASVS V12.1: el rechazo de un archivo subido es una denegación de entrada; un usuario que sube archivos
        // malos no debe inundar el log ni Sentry con trazas, ni dejar en el log texto que fabricó el archivo.
        var fabrica = new FabricaLoggerFalsa();
        var behavior = Construir<FalsaQuery, string>(fabrica);

        var acto = async () => await behavior.Handle(
            new FalsaQuery(),
            _ => throw new ArchivoRechazadoException("contenido-del-archivo"),
            CancellationToken.None);

        await acto.Should().ThrowAsync<ArchivoRechazadoException>();
        var evento = fabrica.Logger.Eventos.Should().ContainSingle().Subject;
        evento.Nivel.Should().Be(LogLevel.Warning);
        evento.Excepcion.Should().BeNull();
        evento.Mensaje.Should().Contain("Archivo.Rechazado").And.NotContain("contenido-del-archivo");
    }

    [Fact]
    public async Task Una_cola_que_cambia_mientras_se_lee_se_registra_como_aviso_y_no_suma_fallo_a_la_ventana_de_salud()
    {
        var alerta = new AlertaOperativaFalsa();
        var fabrica = new FabricaLoggerFalsa();
        var behavior = new LoggingBehavior<FalsaQuery, string>(
            fabrica, new CurrentUserServiceFalso(UsuarioId, "GestorCae", TenantId), new TenantActualFalso(TenantId),
            new VentanaSaludOperativa(alerta));

        // 50 desenlaces llenan la ventana: si contasen como fallo, saldría la alerta crítica.
        for (var i = 0; i < 50; i++)
        {
            var acto = () => behavior.Handle(
                new FalsaQuery(), _ => throw new ColaValidacionCambianteException(), CancellationToken.None);
            await acto.Should().ThrowAsync<ColaValidacionCambianteException>();
        }

        alerta.Alertas.Should().BeEmpty();
        fabrica.Logger.Eventos.Should().HaveCount(50).And.OnlyContain(e =>
            e.Nivel == LogLevel.Warning && e.Excepcion == null && e.Mensaje.Contains("Inbound.ColaValidacionCambiante"));
    }

    [Fact]
    public async Task Una_cancelacion_no_se_registra_como_error()
    {
        // En Blazor Server se cancelan requests continuamente (navegación,
        // debounce reemplazado); tratarlo como error llenaría Sentry de ruido.
        var fabrica = new FabricaLoggerFalsa();
        var behavior = Construir<FalsoCommand, Result>(fabrica);

        var acto = async () => await behavior.Handle(
            new FalsoCommand("12345678Z"),
            _ => throw new OperationCanceledException(),
            CancellationToken.None);

        await acto.Should().ThrowAsync<OperationCanceledException>();
        fabrica.Logger.Eventos.Should().ContainSingle().Which.Nivel.Should().Be(LogLevel.Debug);
    }

    // MJ-06: el histograma de latencia lleva la etiqueta «Resultado» para poder calcular SLI de disponibilidad
    // (exito / fallo de negocio / excepcion) sin números de SLO. Request propio para no mezclar con otros tests.
    private record RequestMedido : ICommand;

    private static async Task<List<(double Valor, string? Resultado)>> MedirAsync(Func<LoggingBehavior<RequestMedido, Result>, Task> acto)
    {
        var medidas = new List<(double, string?)>();
        using var oyente = new System.Diagnostics.Metrics.MeterListener();
        oyente.InstrumentPublished = (instrumento, o) =>
        {
            // Por nombre y no por Observabilidad.DuracionComandoMs: el callback se dispara durante su inicializador estático.
            if (instrumento.Name == "caemanager.comando.duracion_ms") o.EnableMeasurementEvents(instrumento);
        };
        oyente.SetMeasurementEventCallback<double>((_, valor, etiquetas, _) =>
        {
            string? request = null, resultado = null;
            foreach (var etiqueta in etiquetas)
            {
                if (etiqueta.Key == "Request") request = etiqueta.Value as string;
                if (etiqueta.Key == "Resultado") resultado = etiqueta.Value as string;
            }
            if (request == nameof(RequestMedido)) lock (medidas) medidas.Add((valor, resultado));
        });
        oyente.Start();

        try { await acto(Construir<RequestMedido, Result>(new FabricaLoggerFalsa())); }
        catch (Exception) { /* la propagación ya la fijan otros tests; aquí solo se mide */ }
        return medidas;
    }

    [Fact]
    public async Task La_latencia_de_un_exito_lleva_la_etiqueta_exito()
    {
        var medidas = await MedirAsync(b => b.Handle(new RequestMedido(), _ => Task.FromResult(Result.Exito()), CancellationToken.None));

        medidas.Should().ContainSingle().Which.Resultado.Should().Be("exito");
    }

    [Fact]
    public async Task La_latencia_de_un_result_fallido_lleva_la_etiqueta_fallo()
    {
        var error = Error.Crear("Autorizacion.SoloLectura", "Tu rol no permite escribir.");

        var medidas = await MedirAsync(b => b.Handle(new RequestMedido(), _ => Task.FromResult(Result.Fallo(error)), CancellationToken.None));

        medidas.Should().ContainSingle().Which.Resultado.Should().Be("fallo");
    }

    [Fact]
    public async Task La_latencia_de_una_excepcion_se_mide_con_la_etiqueta_excepcion()
    {
        var medidas = await MedirAsync(b => b.Handle(new RequestMedido(), _ => throw new InvalidOperationException("x"), CancellationToken.None));

        medidas.Should().ContainSingle().Which.Resultado.Should().Be("excepcion");
    }

    [Fact]
    public async Task Pedir_credenciales_sin_2FA_se_mide_como_fallo_y_no_como_excepcion()
    {
        var medidas = await MedirAsync(b => b.Handle(
            new RequestMedido(), _ => throw new SegundoFactorRequeridoParaCredencialesException(), CancellationToken.None));

        medidas.Should().ContainSingle().Which.Resultado.Should().Be("fallo");
    }

    [Fact]
    public async Task Un_archivo_rechazado_se_mide_como_fallo_y_no_como_excepcion()
    {
        var medidas = await MedirAsync(b => b.Handle(
            new RequestMedido(), _ => throw new ArchivoRechazadoException("x"), CancellationToken.None));

        medidas.Should().ContainSingle().Which.Resultado.Should().Be("fallo");
    }

    [Fact]
    public async Task Una_cola_que_cambia_mientras_se_lee_se_mide_como_fallo_y_no_como_excepcion()
    {
        var medidas = await MedirAsync(b => b.Handle(
            new RequestMedido(), _ => throw new ColaValidacionCambianteException(), CancellationToken.None));

        medidas.Should().ContainSingle().Which.Resultado.Should().Be("fallo");
    }

    [Fact]
    public async Task Una_cancelacion_no_entra_en_el_histograma_de_latencia()
    {
        var medidas = await MedirAsync(b => b.Handle(new RequestMedido(), _ => throw new OperationCanceledException(), CancellationToken.None));

        medidas.Should().BeEmpty("navegar o reemplazar un debounce no es ni éxito ni fallo del servicio");
    }

    // IN-34, parte 2: el ámbito de lote de la ventana de salud. 50 desenlaces llenan la ventana (VentanaSaludOperativa), y con 50
    // fallos seguidos la tasa de error es del 100 %: si contasen, saldría la alerta crítica.

    private static LoggingBehavior<FalsoCommand, Result> ConVentana(AlertaOperativaFalsa alerta) =>
        new(new FabricaLoggerFalsa(), new CurrentUserServiceFalso(UsuarioId, "GestorCae", TenantId), new TenantActualFalso(TenantId),
            new VentanaSaludOperativa(alerta));

    private static readonly Error RechazoDeNegocio = Error.Crear("Empresa.CifDuplicado", "Ya existe una Empresa con este CIF.");

    [Fact]
    public async Task Un_rechazo_anidado_en_un_lote_no_cuenta_en_la_ventana_de_salud_y_sigue_en_el_log()
    {
        var alerta = new AlertaOperativaFalsa();
        var fabrica = new FabricaLoggerFalsa();
        var behavior = new LoggingBehavior<FalsoCommand, Result>(
            fabrica, new CurrentUserServiceFalso(UsuarioId, "GestorCae", TenantId), new TenantActualFalso(TenantId),
            new VentanaSaludOperativa(alerta));

        using (AmbitoLoteDeSalud.Abrir())
        {
            for (var i = 0; i < 50; i++)
                await behavior.Handle(new FalsoCommand("x"), _ => Task.FromResult(Result.Fallo(RechazoDeNegocio)), CancellationToken.None);
            // Una excepción anidada tampoco cuenta aquí: sube hasta la petición de lote, que cuenta al terminar. 50 de cada
            // clase, para que cualquier rama que contase llenara la ventana.
            for (var i = 0; i < 50; i++)
            {
                var lanzar = () => behavior.Handle(new FalsoCommand("x"), _ => throw new InvalidOperationException(), CancellationToken.None);
                await lanzar.Should().ThrowAsync<InvalidOperationException>();
            }
            fabrica.Logger.Eventos.Should().HaveCount(100, "fuera de la ventana de salud, cada envío anidado se sigue registrando");
            for (var i = 0; i < 50; i++)
            {
                var rechazar = () => behavior.Handle(new FalsoCommand("x"), _ => throw new ArchivoRechazadoException("x"), CancellationToken.None);
                await rechazar.Should().ThrowAsync<ArchivoRechazadoException>();
            }
        }

        alerta.Alertas.Should().BeEmpty("los rechazos por fila de un lote no son fallos del sistema");
    }

    [Fact]
    public async Task Un_fallo_de_nivel_superior_si_cuenta_en_la_ventana_de_salud_tambien_despues_de_cerrar_un_lote()
    {
        var alerta = new AlertaOperativaFalsa();
        var behavior = ConVentana(alerta);

        using (AmbitoLoteDeSalud.Abrir())
            await behavior.Handle(new FalsoCommand("x"), _ => Task.FromResult(Result.Fallo(RechazoDeNegocio)), CancellationToken.None);
        for (var i = 0; i < 50; i++)
            await behavior.Handle(new FalsoCommand("x"), _ => Task.FromResult(Result.Fallo(RechazoDeNegocio)), CancellationToken.None);

        alerta.Alertas.Should().ContainSingle(a => a.Nivel == NivelAlertaOperativa.Critica);
    }

    [Fact]
    public async Task Una_tarea_que_copio_el_lote_vuelve_a_contar_cuando_el_lote_se_cierra()
    {
        var alerta = new AlertaOperativaFalsa();
        var behavior = ConVentana(alerta);
        var cerrado = new TaskCompletionSource();
        Task tarea;

        using (AmbitoLoteDeSalud.Abrir())
            tarea = Task.Run(async () =>
            {
                await cerrado.Task;
                for (var i = 0; i < 50; i++)
                    await behavior.Handle(new FalsoCommand("x"), _ => Task.FromResult(Result.Fallo(RechazoDeNegocio)), CancellationToken.None);
            });
        cerrado.SetResult();
        await tarea;

        alerta.Alertas.Should().ContainSingle(a => a.Nivel == NivelAlertaOperativa.Critica,
            "un lote cerrado no deja de contar en una tarea que siguió viva");
    }

    private static LoggingBehavior<TRequest, TResponse> Construir<TRequest, TResponse>(
        FabricaLoggerFalsa fabrica, IClienteActivoSeleccionado? seleccion = null)
        where TRequest : notnull
        => new(
            fabrica, new CurrentUserServiceFalso(UsuarioId, "GestorCae", TenantId), new TenantActualFalso(TenantId),
            new VentanaSaludOperativa(new AlertaOperativaFalsa()), seleccion);

    private sealed class SeleccionFalsa(Guid? asignacionOperacionId = null, Guid? sesionPrivilegiadaId = null)
        : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => TenantId;
        public Guid? AsignacionOperacionIdSeleccionada => asignacionOperacionId;
        public Guid? SesionPrivilegiadaIdSeleccionada => sesionPrivilegiadaId;
    }

    private sealed class TenantActualFalso(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    private sealed record EventoLog(
        LogLevel Nivel, string Mensaje, Exception? Excepcion, IReadOnlyDictionary<string, object?> Propiedades);

    private sealed class FabricaLoggerFalsa : ILoggerFactory
    {
        public LoggerFalso Logger { get; } = new();

        public ILogger CreateLogger(string categoryName) => Logger;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
    }

    private sealed class LoggerFalso : ILogger
    {
        public List<EventoLog> Eventos { get; } = [];
        public List<Dictionary<string, object?>> Ambitos { get; } = [];

        public IDisposable BeginScope<TState>(TState state) where TState : notnull
        {
            if (state is IEnumerable<KeyValuePair<string, object?>> pares)
                Ambitos.Add(new Dictionary<string, object?>(pares));

            return new AmbitoVacio();
        }

        // Debug incluido a propósito: los tests comprueban que una Query
        // rápida se queda en Debug, así que el logger falso no puede filtrar
        // por nivel.
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var propiedades = state is IEnumerable<KeyValuePair<string, object?>> pares
                ? pares.ToDictionary(p => p.Key, p => p.Value)
                : new Dictionary<string, object?>();

            // El mensaje sin formatear ({OriginalFormat}) es el que lleva los
            // nombres de propiedad; el formateado, los valores. Se concatenan
            // para que un solo assert cubra ambos.
            var mensajeFormateado = formatter(state, exception);
            var plantilla = propiedades.TryGetValue("{OriginalFormat}", out var original)
                ? original?.ToString() ?? string.Empty
                : string.Empty;

            Eventos.Add(new EventoLog(logLevel, $"{plantilla} :: {mensajeFormateado}", exception, propiedades));
        }

        private sealed class AmbitoVacio : IDisposable
        {
            public void Dispose() { }
        }
    }
}
