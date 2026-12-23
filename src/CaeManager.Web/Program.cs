using ApexCharts;
using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Infrastructure.Autenticacion;
using CaeManager.Infrastructure.Configuracion;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Seed;
using CaeManager.Web.Api.Comercial;
using CaeManager.Web.Api.Integraciones;
using CaeManager.Web.Api.V1;
using CaeManager.Web.Components;
using CaeManager.Web.Components.Account;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Asignaciones;
using CaeManager.Web.Features.AsistenteIa;
using CaeManager.Web.Features.Auditoria;
using CaeManager.Web.Features.BusquedaGlobal;
using CaeManager.Web.Features.Centros;
using CaeManager.Web.Features.Clientes;
using CaeManager.Web.Features.Comunicaciones;
using CaeManager.Web.Features.CuadroDireccion;
using CaeManager.Web.Features.Documentos;
using CaeManager.Web.Features.Empresas;
using CaeManager.Web.Features.Extension;
using CaeManager.Web.Features.Importacion;
using CaeManager.Web.Features.Inbound.AccesoFisico;
using CaeManager.Web.Features.Inbound.ContratosAcceso;
using CaeManager.Web.Features.Inbound.TenantTec;
using CaeManager.Web.Features.Inbound.Validacion;
using CaeManager.Web.Features.Facturacion;
using CaeManager.Web.Features.Incidencias;
using CaeManager.Web.Features.Integraciones.Endpoints;
using CaeManager.Web.Features.Subcontratas;
using CaeManager.Web.Features.Visitas;
using CaeManager.Web.Features.Vehiculos;
using CaeManager.Web.Features.Proyectos;
using CaeManager.Web.Features.Gestiones;
using CaeManager.Web.Features.Plataforma;
using CaeManager.Web.Features.Tenants;
using CaeManager.Web.Features.Trabajadores;
using CaeManager.Web.Features.Contacto;
using CaeManager.Web.Reportes;
using CaeManager.Web.Services;
using CaeManager.Web.Services.Autorizacion;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using PdfSharp.Fonts;
using Sentry;
using Serilog;
using System.Globalization;
using System.Text.Json.Serialization;

// El resolver de fuentes de PDFsharp 6 es global e independiente del ciclo de
// vida de DI — se registra una sola vez al arrancar (ver EmbeddedFontResolver).
GlobalFontSettings.FontResolver = new EmbeddedFontResolver();

// Proceso aparte de Herramientas PDF (UnidorPdfEnProcesoAparte y DivisorPdfEnProcesoAparte): abre los PDF ajenos con su
// límite de memoria y de tiempo y termina, antes de leer configuración, conectar con la base de datos o configurar el
// registro.
if (args is [CaeManager.Infrastructure.HerramientasPdf.ProcesoHerramientasPdf.Argumento])
{
    CaeManager.Infrastructure.HerramientasPdf.ProcesoHerramientasPdf.PreferirComoVictimaDeFaltaDeMemoria();
    using var entradaProcesoPdf = Console.OpenStandardInput();
    using var salidaProcesoPdf = Console.OpenStandardOutput();
    Environment.Exit(CaeManager.Infrastructure.HerramientasPdf.ProcesoHerramientasPdf.Ejecutar(entradaProcesoPdf, salidaProcesoPdf));
}

var builder = WebApplication.CreateBuilder(args);

// S-B-6: en Production no se arranca con la válvula que deja el tráfico en la
// identidad propietaria, exenta de RLS. ResolverCadenaDeTrafico repite la
// comprobación; aquí falla antes de registrar nada.
InfrastructureServiceCollectionExtensions.RechazarIdentidadAdministrativaEnProduccion(builder.Configuration, builder.Environment);

// es-ES es el fallback del proceso para toda ejecución sin una cultura de
// petición explícita (HostedServices, workers, arranque). Dentro de cada
// petición, RequestLocalization (más abajo) sustituye CurrentCulture y
// CurrentUICulture por la del usuario —es-ES, o ca-ES con el catalán
// encendido, desde la cookie que proyecta ApplicationUser.Idioma, ver
// CulturaUsuarioCookie—. No se retira
// este default: los procesos fuera de una petición no están auditados para
// fijar su cultura por sí mismos, y sin él pasarían a la del contenedor.
var culturaEspanola = new CultureInfo(CulturaUsuarioCookie.CulturaEspanol);
CultureInfo.DefaultThreadCurrentCulture = culturaEspanola;
CultureInfo.DefaultThreadCurrentUICulture = culturaEspanola;

// Logging estructurado con Serilog — sustituye al proveedor de logging por
// defecto de Microsoft.Extensions.Logging (la sección "Logging" del
// appsettings ya no se usa; los niveles ahora se leen de "Serilog", con el
// mismo mecanismo de env vars que el resto de la app, p. ej.
// Serilog__MinimumLevel__Default=Warning). Los sitios que ya hacen
// logger.LogInformation/LogWarning/LogError (IdentitySeeder,
// DatosPruebaSeeder) no necesitan cambios: solo se sustituye el proveedor,
// no la API de ILogger.
//
// La ruta del sink de archivo sigue el mismo patrón que
// DataProtection:RutaClaves / AlmacenamientoArchivos:Ruta (relativa al
// content root si no es absoluta) en vez de vivir dentro del JSON de
// Serilog, para poder fijarla con una única variable de entorno con el
// mismo estilo de clave en español que el resto de esta app.
var rutaLogs = builder.Configuration["Logging:RutaArchivo"] ?? "App_Data/logs/log-.txt";
var rutaLogsAbsoluta = Path.IsPathRooted(rutaLogs)
    ? rutaLogs
    : Path.Combine(builder.Environment.ContentRootPath, rutaLogs);

// Sink de logs en la nube (Seq): inerte mientras "Serilog:Seq:ServerUrl" no
// esté configurado — mismo patrón "funciona sin configurar, se endurece con
// una variable de entorno en producción" que Sentry, KMS o Backups. Sin él,
// los logs viven solo en el volumen del contenedor y desaparecen con él, que
// es justo lo que hace indiagnosticable un incidente (P1-10 de
// Project-Hydra-Negocio/MATURITY_REVIEW.md). Seq acepta tanto una instancia propia
// como Seq cloud; la ApiKey es opcional porque una instancia sin
// autenticación no la pide.
var urlSeq = builder.Configuration["Serilog:Seq:ServerUrl"];
var apiKeySeq = builder.Configuration["Serilog:Seq:ApiKey"];

builder.Host.UseSerilog((context, services, loggerConfiguration) =>
{
    loggerConfiguration
        .ReadFrom.Configuration(context.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        // Sin esto, los eventos de varias réplicas o de varios despliegues
        // se mezclan sin poder separarse una vez en la nube.
        .Enrich.WithProperty("Aplicacion", "CaeManager")
        .Enrich.WithProperty("Entorno", context.HostingEnvironment.EnvironmentName)
        .WriteTo.Console()
        .WriteTo.File(rutaLogsAbsoluta, rollingInterval: RollingInterval.Day, retainedFileCountLimit: 31);

    if (!string.IsNullOrWhiteSpace(urlSeq))
        loggerConfiguration.WriteTo.Seq(urlSeq, apiKey: apiKeySeq);
});

// Error tracking con Sentry — la cuenta existe; si "Sentry:Dsn" no está
// configurado en un entorno, la SDK queda inerte por diseño propio: no envía
// nada, no lanza, no bloquea el arranque. IMPORTANTE: hay que pasar explícitamente "" (no null) para que
// quede inerte — un Dsn null hace que Sentry.SentrySdk.InitHub lance
// ArgumentNullException en el arranque en vez de desactivarse en silencio
// (comprobado en local, no es el comportamiento que sugiere la documentación
// a primera vista). El middleware de Sentry se registra internamente vía
// IStartupFilter y envuelve TODO el pipeline HTTP, incluido
// app.UseExceptionHandler("/Error", ...) más abajo — captura la excepción
// real para reportarla y la deja seguir su curso normal hacia la página de
// error genérica ya existente (ver Project-Hydra-Negocio/tecnico/ARCHITECTURE.md, "Excepciones reservadas
// para errores verdaderamente inesperados"). EXCEPCIÓN medida (2026-09-23,
// ver RevalidacionClienteActivoMiddleware): una petición abortada por el
// cliente (OperationCanceledException de contexto.RequestAborted) nunca llega
// hasta aquí —ese middleware la captura él mismo, en cualquier entorno,
// antes de que se propague hasta este envoltorio de Sentry. No es un caso
// nuevo de "Sentry no ve esto": en producción (fuera de Development) ya no
// lo veía ANTES de que existiera ese middleware, porque
// Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware trata ese mismo
// caso a su vez (499, log a Debug de su propio logger, sin fijar
// IExceptionHandlerFeature.Error, sin relanzar — confirmado por
// decompilación). Lo que ese middleware nuevo cierra es Development, el
// único entorno donde faltaba ese tratamiento y la excepción subía cruda.
builder.WebHost.UseSentry(options =>
{
    options.Dsn = builder.Configuration["Sentry:Dsn"] ?? string.Empty;
    options.Environment = builder.Environment.EnvironmentName;
    // SendDefaultPii, TracesSampleRate, TracesSampler, EnableLogs, MaxRequestBodySize e IncludeActivityData no se fijan
    // aquí, ni el filtro de transacciones: los apaga PrivacidadDeSentry.Configurar, al final de este bloque, aunque la
    // sección «Sentry» de la configuración los encienda.

    // D-2: CaptureFailedRequests viene a true por defecto en Sentry.AspNetCore
    // (FailedRequestTargets = [".*"], FailedRequestStatusCodes = 500-599),
    // así que captura TODA petición HTTP saliente que responda 5xx — incluida
    // la que hace el propio exportador OTLP contra Seq (más abajo) cuando Seq
    // está caído. El exportador no tiene backoff propio, así que un Seq caído
    // sostenido generaba un evento de Sentry por cada POST fallido a
    // /ingest/otlp/v1/* — 6.362 en 6 días fue el issue DOTNET-7: el propio
    // recolector de errores queda instrumentado por su compañero de
    // instrumentación. Recuperar Seq no es competencia de este filtro (exige
    // el VPS); lo que sí es responsabilidad de este código es que esa caída
    // no ahogue el resto de Sentry. Ver CortacircuitoEventosSeqCaido para el
    // porqué de "acotado a Seq" y "throttle, no silencio total".
    var cortacircuitoSeq = string.IsNullOrWhiteSpace(urlSeq) ? null : new CortacircuitoEventosSeqCaido(urlSeq);

    // Ninguna petición saliente lleva sentry-trace ni baggage (el valor por defecto las manda a todo host, también a
    // las plataformas CAE externas); las migas de pan y los eventos salen con solo el origen de la URL de su petición
    // HTTP, marcada o no, solo con las cabeceras de su lista blanca y sin URLs ni correos en el mensaje de las migas; sin
    // datos personales por defecto, sin transacciones ni logs de Sentry; el 5xx de una petición marcada por llevar
    // identificadores en la ruta no se envía: ver PrivacidadDeSentry y TrazasSinIdentificadoresEnLaRuta. El filtro de aquí va
    // dentro del único SetBeforeSend, el de PrivacidadDeSentry, y corre antes de que el evento pierda la ruta. Va al
    // final para que nada de lo anterior lo sustituya.
    PrivacidadDeSentry.Configurar(options, (sentryEvent, pista) =>
        TrazasSinIdentificadoresEnLaRuta.FiltrarEvento(sentryEvent, pista) is { } evento
        && cortacircuitoSeq?.DebeDescartar(evento) != true
            ? evento
            : null);
});

// OpenTelemetry (Horizonte 2.3 del plan macro): trazas de MediatR (un span
// por Command/Query, ver LoggingBehavior/Observabilidad), HTTP entrante y
// saliente (incluidas las llamadas de AsistenteIa a Anthropic
// OCR) y EF Core, más las 4 métricas que pide el plan (latencia por comando,
// profundidad de cola de IA, circuitos activos, documentos
// procesados/hora — ver Observabilidad.cs y ProcesadorAnalisisDocumentoHostedService)
// — todo exportado por OTLP al mismo Seq que ya recibe los logs
// correlacionados (WriteTo.Seq más arriba). Seq habla OTLP nativamente desde
// 2024.1 (trazas y métricas, endpoints /ingest/otlp/v1/*), así que esto
// reutiliza el backend ya desplegado (docker-compose.produccion.yml) en vez
// de sumar Jaeger/Prometheus/Grafana para un despliegue de un solo operador
// — la misma razón por la que el plan lo sugiere como primera opción.
// Reutiliza las dos variables del sink de logs de arriba: el mismo
// "Serilog:Seq:ApiKey" también autentica el ingest de OTLP (cabecera
// X-Seq-ApiKey, ver la documentación de Seq), y el mismo principio "inerte
// por defecto" — sin "Serilog:Seq:ServerUrl" no se registra ningún pipeline
// de OpenTelemetry, ni exportador ni instrumentación. El
// ActivitySource/Meter de Observabilidad siguen existiendo igualmente
// (LoggingBehavior y el resto los usan sin condición), pero sin listener
// StartActivity devuelve null y las métricas no tienen a quién exportar: el
// coste es marginal, no una llamada de red que reintentar en bucle.
//
// MJ-06: fracción de trazas que se exporta (Observabilidad:MuestreoTrazas, 0 a 1; sin valor, todas). Se valida siempre
// al arrancar, haya o no Seq. Solo afecta a las trazas: las métricas, que alimentan los SLI, van siempre completas.
var muestreoTrazas = MuestreoDeTrazas.Leer(builder.Configuration);

if (!string.IsNullOrWhiteSpace(urlSeq))
{
    var otlpTracesUrl = new Uri($"{urlSeq.TrimEnd('/')}/ingest/otlp/v1/traces");
    var otlpMetricsUrl = new Uri($"{urlSeq.TrimEnd('/')}/ingest/otlp/v1/metrics");

    void ConfigurarExportadorSeq(OtlpExporterOptions opciones, Uri endpoint)
    {
        opciones.Endpoint = endpoint;
        opciones.Protocol = OtlpExportProtocol.HttpProtobuf;
        if (!string.IsNullOrWhiteSpace(apiKeySeq))
            opciones.Headers = $"X-Seq-ApiKey={apiKeySeq}";
    }

    builder.Services.AddOpenTelemetry()
        .ConfigureResource(recurso => recurso.AddService(
            "CaeManager", serviceVersion: typeof(Program).Assembly.GetName().Version?.ToString()))
        .WithTracing(tracing => tracing
            .SetSampler(MuestreoDeTrazas.Crear(muestreoTrazas))
            // MediatR: ver Observabilidad.ActivitySource / LoggingBehavior.
            .AddSource(Observabilidad.NombreOrigen)
            // HTTP entrante (páginas Razor, endpoints, API v1) y saliente
            // (Anthropic OCR, Microsoft Graph...). Se excluyen las peticiones marcadas con identificadores en
            // la ruta (TrazasSinIdentificadoresEnLaRuta). Graph aporta una traza con la plantilla del buzón compartido.
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation(TrazasSinIdentificadoresEnLaRuta.ConfigurarInstrumentacionHttp)
            // EF Core: la traza real de cada SELECT/INSERT/UPDATE — lo que
            // permite ver si una latencia alta de comando viene de la cola
            // de PuertaAccesoDatos o de la consulta misma.
            .AddEntityFrameworkCoreInstrumentation()
            .AddOtlpExporter(opciones => ConfigurarExportadorSeq(opciones, otlpTracesUrl)))
        .WithMetrics(metrics => metrics
            .AddMeter(Observabilidad.NombreOrigen)
            // MJ-06: SLI de base de datos (pool de conexiones y comandos de Npgsql) y de runtime (GC, hilos, pool de
            // hilos). Ambos son Meters nativos —Npgsql desde su versión 8 y System.Runtime desde .NET 9—, así que
            // no hay paquete nuevo que añadir.
            .AddMeter("Npgsql")
            .AddMeter("System.Runtime")
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddOtlpExporter(opciones => ConfigurarExportadorSeq(opciones, otlpMetricsUrl)));
}

builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);
builder.Services.AddHttpContextAccessor();
// Cookie de antiforgery con Secure cuando la peticion es HTTPS (ver
// AntiforgeryDeTalveg): sin esto rige CookieSecurePolicy.None.
builder.Services.AddAntiforgery(AntiforgeryDeTalveg.Configurar);
// Fuera de Development, Smtp:UrlBasePublica es obligatoria (https): sin ella no
// hay enlaces de cuenta seguros y la aplicación no arranca (ValidadorUrlBasePublica).
builder.Services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<CaeManager.Infrastructure.Email.SmtpEmailOptions>, CaeManager.Infrastructure.Email.ValidadorUrlBasePublica>();
builder.Services.AddOptions<CaeManager.Infrastructure.Email.SmtpEmailOptions>().ValidateOnStart();
builder.Services.AddSingleton<EnlacesPublicos>();
builder.Services.AddSingleton<RecuperacionContrasena>();
// Misma instancia en los componentes y en el host (la cola es suya).
builder.Services.AddSingleton<IHostedService, RecuperacionContrasena>(sp => sp.GetRequiredService<RecuperacionContrasena>());

// S-C-3 (ASVS 4.0.3 V12.1.1): topes de lo que retiene la Subida múltiple de
// Documentos, en temporales y no en memoria del circuito (ver OpcionesSubidaMasiva);
// los tres tienen que ser positivos o la aplicación no arranca.
builder.Services.AddOptions<CaeManager.Web.Documentos.OpcionesSubidaMasiva>()
    .Bind(builder.Configuration.GetSection(CaeManager.Web.Documentos.OpcionesSubidaMasiva.SeccionConfiguracion))
    .Validate(o => o.SonValidas())
    .ValidateOnStart();
builder.Services.AddSingleton<CaeManager.Web.Documentos.CuotaSubidaMasiva>();

// Textos de interfaz en recursos .resx (IStringLocalizer<T>): sin esto no hay
// IStringLocalizerFactory que resolver, aunque las culturas estén configuradas.
builder.Services.AddLocalization();

// Idioma por usuario, no por navegador: el único proveedor es la cookie de
// cultura, que proyecta ApplicationUser.Idioma (ver CulturaUsuarioCookie).
// El catalán, apagado por defecto (Localizacion:CatalanHabilitado, ver
// OpcionesLocalizacion): mientras lo esté, solo se sirve es-ES.
builder.Services.Configure<OpcionesLocalizacion>(
    builder.Configuration.GetSection(OpcionesLocalizacion.SeccionConfiguracion));
builder.Services.AddOptions<RequestLocalizationOptions>()
    .Configure<Microsoft.Extensions.Options.IOptions<OpcionesLocalizacion>>((opciones, localizacion) =>
        CulturaUsuarioCookie.ConfigurarLocalizacion(opciones, localizacion.Value));
builder.Services.AddScoped<ICurrentUserService, CurrentUserService>();
// Identidad de AUDITORIA, separada de la de autorizacion (ADR-011 § 8.5): hoy
// resuelven al mismo usuario, pero solo la primera sera simulable el dia que
// exista la impersonacion.
builder.Services.AddScoped<IActorAuditoria, ActorAuditoriaDesdeSesion>();
builder.Services.AddScoped<IClienteActivoSeleccionado, CaeManager.Web.Services.ClienteActivoSeleccionado>();
// Guarda de pestaña obsoleta (D-6 b, R-2): la selección vigente de cada sesión de navegador, en memoria del proceso.
builder.Services.AddSingleton<CaeManager.Web.Services.RegistroSeleccionVigente>();
builder.Services.AddScoped<IGuardaSeleccionVigente, CaeManager.Web.Services.GuardaSeleccionVigente>();
// E-05: la última sustitución de rol registrada por sesión, en memoria del proceso; el log de RolEfectivoDelWorkspaceMiddleware
// solo se escribe cuando cambia (ver RegistroDeCambiosDeRolEfectivo).
builder.Services.AddSingleton(_ => new CaeManager.Web.Services.RegistroDeCambiosDeRolEfectivo(TimeProvider.System));
// Una petición de la extensión ya resuelta no se vuelve a autenticar (ver EvaluadorPoliticaExtension).
builder.Services.AddTransient<Microsoft.AspNetCore.Authorization.Policy.IPolicyEvaluator, CaeManager.Web.Services.EvaluadorPoliticaExtension>();
builder.Services.AddSingleton<CaeManager.Web.Services.IContadorPendientesSelectorTenant>(
    _ => new CaeManager.Web.Services.ContadorPendientesSelectorTenant(TimeProvider.System));
builder.Services.AddScoped<CaeManager.Web.Services.ILectorRecientesSelectorTenant, CaeManager.Web.Services.LectorRecientesSelectorTenant>();
builder.Services.AddScoped<CaeManager.Web.Services.ILectorPapelRecordadoSelectorTenant, CaeManager.Web.Services.LectorPapelRecordadoSelectorTenant>();
// Contexto del marco (pieza 1.3): un despacho por ámbito, compartido por los componentes del marco. Scoped (petición o
// circuito), nunca singleton, y también como IMemoPorContexto, la MISMA instancia, para que cada Command lo descarte.
builder.Services.AddScoped<CaeManager.Web.Components.Layout.ContextoMarcoDelAmbito>();
builder.Services.AddScoped<CaeManager.Application.Common.IMemoPorContexto>(
    sp => sp.GetRequiredService<CaeManager.Web.Components.Layout.ContextoMarcoDelAmbito>());
builder.Services.AddScoped<CaeManager.Application.Tenants.IVistaVocabularioPreviewService, CaeManager.Web.Services.VistaVocabularioPreviewCookie>();
// Lente de demo (selector Dirección / Coordinador CAE / Gestor CAE): APAGADA por defecto y solo
// para cuentas y Tenants de demo. Vive aqui y no en AddInfrastructure a proposito: un host sin la
// cookie de Web (worker, herramientas) no tiene lente, y AlcanceDatosService la trata como opcional.
builder.Services.Configure<CaeManager.Infrastructure.Autorizacion.VistaDemoOptions>(
    builder.Configuration.GetSection(CaeManager.Infrastructure.Autorizacion.VistaDemoOptions.SeccionConfiguracion));
// Mi trabajo oculto para la demo del 2026-11-10 (MiTrabajo:Oculto=false lo devuelve): ver MiTrabajoVisibilidad.
CaeManager.Web.Components.Layout.MiTrabajoVisibilidad.RegistrarOpcion(builder.Services, builder.Configuration);
builder.Services.AddScoped<CaeManager.Web.Features.Cumplimiento.VentanasObligatorias>();
// Pantallas de Inbound (contratos de acceso): sus lecturas sin backend fusionado van detrás de interfaces de Web con
// implementación vacía (marca «shortcut: sin backend»). La línea Inbound la lee LineaInboundVigenteQuery y falla cerrado.
CaeManager.Web.Features.Inbound.InboundServicios.Registrar(builder.Services, builder.Configuration);
CaeManager.Web.Features.Comunicaciones.ComunicacionesServicios.Registrar(builder.Services);
builder.Services.AddScoped<CaeManager.Application.VistaDemo.ISolicitudVistaDemo, CaeManager.Web.Services.VistaDemoCookie>();
builder.Services.AddScoped<CaeManager.Application.VistaDemo.IVistaDemoActual, CaeManager.Infrastructure.Autorizacion.VistaDemoActual>();
builder.Services.AddScoped<CaeManager.Web.Services.TemaCookie>();
builder.Services.AddScoped<ITenantActual, CaeManager.Web.Services.TenantActual>();
// Scoped: cachea por circuito si la sesión es de soporte, para que registrar
// una interacción no cueste una consulta (ver TrazaSoporteService).
builder.Services.AddScoped<CaeManager.Web.Services.TrazaSoporteService>();
builder.Services.AddScoped<CaeManager.Web.Services.IVentanaDeSoporteActual>(
    sp => sp.GetRequiredService<CaeManager.Web.Services.TrazaSoporteService>());
// El día de negocio es el de Europe/Madrid (DiaDeNegocio): si la imagen no trae
// tzdata, que el arranque falle aquí y no en la primera fecha que se juzgue.
_ = CaeManager.Domain.Common.DiaDeNegocio.Zona;
// Reloj de AvisoVentanaSoporte; inyectable para poder fijar la hora en los tests.
// El arnés E2E (solo Development) registra aquí un reloj desplazado; es el último AddSingleton de TimeProvider y por eso gana a los TryAdd anteriores: ver RelojDesplazadoPorFichero.
CaeManager.Web.Services.RelojDesplazadoPorFichero.Registrar(builder.Services, builder.Configuration, builder.Environment);
Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(builder.Services, TimeProvider.System);
// Antiabuso del alta autónoma: reto de prueba de trabajo, trampas del formulario y dominios desechables.
CaeManager.Web.Features.AltaAutonoma.Antiabuso.AntiabusoAltaServiceCollectionExtensions.AddAntiabusoAlta(builder.Services, builder.Configuration);
// Registro y verificación del correo del alta autónoma: cola en segundo plano y remitente (a fichero en Development).
CaeManager.Web.Features.AltaAutonoma.Registro.RegistroAltaServiceCollectionExtensions.AddRegistroAlta(builder.Services, builder.Environment);
builder.Services.AddScoped<CaeManager.Web.Services.ActividadUsuarioService>();
builder.Services.AddScoped<ToastService>();
// Validación Inbound (Documentos por validar y Validación): cola real, y Validar y Rechazar uno a uno solo con
// Inbound:Validacion:Habilitado=true, en cualquier entorno (OpcionesValidacionInbound; DECISION_LOG 2026-11-17, 2757bac y
// cc7e68e). Producción queda cerrada solo porque allí no se pone la clave: hueco declarado hasta D-12 y B-22.
// Lo demás, «no disponible» hasta B-22/B-24/B-26/B-27.
CaeManager.Web.Features.Inbound.Validacion.ValidacionInboundServiceCollectionExtensions.AddValidacionInbound(
    builder.Services, builder.Configuration);
// Pantallas del Tenant TEC (Inbound): servicios sin backend hasta que entren B-09, B-11 y B-20.
CaeManager.Web.Features.Inbound.TenantTec.Servicios.InboundTenantTecServiceCollectionExtensions.AddInboundTenantTec(builder.Services);
builder.Services.AddScoped<BusquedaGlobalService>();
builder.Services.AddScoped<AsistenteIaService>();
builder.Services.AddScoped<DisponibilidadAsistente>();
builder.Services.AddScoped<CaeManager.Web.Components.Workspace.ContextWorkspaceService>();
builder.Services.AddApexCharts();

builder.Services.AddCascadingAuthenticationState();
var authenticationBuilder = builder.Services
    .AddAuthentication(options =>
    {
        options.DefaultScheme = IdentityConstants.ApplicationScheme;
        options.DefaultSignInScheme = IdentityConstants.ExternalScheme;
    });
authenticationBuilder.AddIdentityCookies();
CaducidadSesion.ProtegerCookiesAuxiliares(builder.Services);

// API pública (P3-29, Project-Hydra-Negocio/MATURITY_REVIEW.md) — todavía no
// anunciada/publicada, pero completa: esquema propio para no heredar el
// FallbackPolicy de cookie (ver policy "ApiPublica" más abajo). El tenant se
// resuelve del claim que rellena el propio handler a partir de la clave, no
// de un parámetro suelto — ver Project-Hydra-Negocio/tecnico/docs/MULTITENANCY.md § 8.
authenticationBuilder.AddScheme<ApiKeyAuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(
    ApiKeyAuthenticationSchemeOptions.NombreEsquema, options => { });

// Clave de Integración del Tenant: esquema propio, para que un fallo aquí no
// pueda convertir un privilegio de Soporte TALVEG en una integración duradera.
authenticationBuilder.AddScheme<ClaveIntegracionAuthenticationSchemeOptions, ClaveIntegracionAuthenticationHandler>(
    ClaveIntegracionAuthenticationSchemeOptions.NombreEsquema, options => { });

// Extensión de navegador (MVP1 de integración con plataformas CAE). Esquema
// propio por el mismo motivo que el de arriba, pero con una diferencia de
// fondo: este NO fabrica claims ni fija un rol: reconstruye el principal del
// usuario con TenantClaimsPrincipalFactory, la misma fábrica del login por
// cookie. Así la extensión ve exactamente la cartera de quien la usa, no todo
// el tenant — ver ExtensionAuthenticationHandler.
authenticationBuilder.AddScheme<ExtensionAuthenticationSchemeOptions, ExtensionAuthenticationHandler>(
    ExtensionAuthenticationSchemeOptions.NombreEsquema, options => { });

// Login corporativo vía Microsoft Entra ID (SSO), opcional — ver
// AzureAdOptions y RestriccionLoginLocalClaimsTransformation. Sin las tres
// variables configuradas, este proveedor externo ni se registra: el login
// local sigue siendo el único camino y se comporta exactamente igual que
// hoy (mismo principio "inerte por defecto" que Sentry/Backups/Anthropic).
var azureAd = builder.Configuration.GetSection(AzureAdOptions.SeccionConfiguracion).Get<AzureAdOptions>() ?? new AzureAdOptions();
builder.Services.AvisarSiConfiguracionAMedias(AzureAdOptions.SeccionConfiguracion, azureAd, azureAd.EstaConfigurado
    ? "El login con Microsoft Entra ID está registrado pero rechaza a todo el mundo hasta que se configure su Tenant destino; la restricción del login local sigue activa."
    : "El login con Microsoft Entra ID NO se ha registrado: el botón «Iniciar sesión con Microsoft» no aparece y el login local es el único camino.");

if (azureAd.EstaConfigurado)
{
    authenticationBuilder.AddOpenIdConnect(IdentityEndpointsExtensions.EsquemaMicrosoft, "Microsoft (empresa)",
        options => InicioSesionMicrosoft.Configurar(options, azureAd));
}

// Intervalo con el que la cookie y el circuito de Blazor vuelven a preguntar
// a la base si la sesión sigue valiendo (stamp rotado o cuenta desactivada).
// Antes eran los 30 minutos por defecto de Identity para la cookie y NADA para
// el circuito: desactivar a alguien no cortaba nada (auditoría de seguridad
// 2026-09-20). Es el tope de cuánto sobrevive una sesión a la desactivación;
// el coste es una lectura de usuario por ventana y sesión activa. El rango
// (de 1 a 60 s, para la sesión y para el circuito) se valida al arrancar en
// IntervalosRevalidacionOptions (S-B-7).
builder.Services.AddIntervalosRevalidacion(builder.Configuration);
builder.Services.AddOptions<SecurityStampValidatorOptions>()
    .Configure<Microsoft.Extensions.Options.IOptions<IntervalosRevalidacionOptions>>((opciones, intervalos) =>
        opciones.ValidationInterval = TimeSpan.FromSeconds(intervalos.Value.SesionSegundos));
// HSTS de 365 días; UseHsts sigue aplicándose solo fuera de Development.
CaducidadSesion.ConfigurarHsts(builder.Services);
builder.Services.AddSingleton<ActividadSesiones>();
// La vigencia de la sesión de origen del token de la extensión (issue #1891): las reglas de la cookie, sin anotar nada.
builder.Services.AddSingleton<CaeManager.Infrastructure.Autenticacion.ISesionOrigenExtension, SesionOrigenExtension>();

builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/cuenta/iniciar-sesion";
    options.AccessDeniedPath = "/acceso-denegado";

    // LV-2: el desafío solo guarda como ReturnUrl la URL de una navegación (GET
    // o HEAD). La ruta de un POST —cambiar de Tenant activo, cerrar sesión— no
    // es un sitio al que volver tras iniciar sesión: el navegador la pediría por
    // GET y recibiría un 404 (ver OmitirReturnUrlEnPeticionesNoNavegables).
    OmitirReturnUrlEnPeticionesNoNavegables.Configurar(options);

    // D-3 (Sentry DOTNET-8, confirmado contra el evento real, no solo el
    // informe): el crash no nace en MainLayout/Blazor — Error.razor ya no
    // depende de ese layout (ver Error.razor) — sino AQUÍ, en
    // AuthenticationMiddleware, antes de que Blazor decida nada.
    // SecurityStampValidator revalida el security stamp del usuario contra
    // la base periódicamente en cada petición autenticada; si la base está
    // caída, agota los 6 reintentos de ConfiguracionDeContexto y lanza
    // RetryLimitExceededException justo en la petición a /Error — la propia
    // pantalla que debería informar del fallo. /Error no muestra nada que
    // dependa del rol ni de si el stamp sigue siendo válido, así que saltarse
    // la revalidación ahí no cede ninguna autorización real.
    OmitirRevalidacionDeStampEnRuta.Configurar(options, "/Error");
    // 30 min sin interacción y 12 h como máximo desde el inicio de sesión; cookie
    // no persistente, y Secure salvo en Development (ver CaducidadSesion).
    CaducidadSesion.Configurar(options, builder.Environment);
});

// Encargo de administración (decisión D-8, 2026-10-08): quien administra por encargo lleva el rol
// elevado en sus claims, así que cumple el [Authorize(Roles = Administrador)] de cualquier página.
// Este handler le niega las de la lista cerrada. Singleton: no tiene estado ni dependencias.
builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationHandler,
    PaginasExcluidasDelEncargoAuthorizationHandler>();
// Con ámbito (no singleton): consulta la política de la Nota interna, que depende de la sesión del circuito.
builder.Services.AddScoped<Microsoft.AspNetCore.Authorization.IAuthorizationHandler,
    CaeManager.Web.Services.Autorizacion.RequisitoEquipoOSoporteConAccesoTotalHandler>();
// Páginas de Outbound por papel (cierre del hueco de B-02b): niega toda página marcada con [PaginaDeOutbound] a quien
// trabaja con papel Inbound, aunque su rol cumpla el [Authorize]. Con ámbito: consulta el papel de la sesión, que se
// resuelve en cada petición HTTP.
builder.Services.AddScoped<Microsoft.AspNetCore.Authorization.IAuthorizationHandler,
    CaeManager.Web.Services.Autorizacion.PaginaDeOutboundPorPapelAuthorizationHandler>();
// Núcleo y Facturación por papel (decisión O-1 (b)): con papel Inbound niega toda página del Núcleo y de Facturación y
// todo endpoint del grupo de abajo, salvo los abiertos de forma explícita. Con ámbito, por lo mismo que el anterior.
builder.Services.AddScoped<Microsoft.AspNetCore.Authorization.IAuthorizationHandler,
    CaeManager.Web.Services.Autorizacion.NucleoCerradoConPapelInboundAuthorizationHandler>();

builder.Services.AddAuthorization(options =>
{
    // Toda página/endpoint requiere sesión iniciada salvo que declare [AllowAnonymous]
    // (como Login) — ver Project-Hydra-Negocio/tecnico/ARCHITECTURE.md, "Autenticación y autorización".
    options.FallbackPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();

    // Fichas 360 con «Nota interna»: equipo por rol, o Sesión Privilegiada de acceso total al Tenant.
    options.AddPolicy(CaeManager.Web.Services.Autorizacion.PoliticasFichas360.TipoDocumento, policy => policy
        .RequireAuthenticatedUser()
        .AddRequirements(new CaeManager.Web.Services.Autorizacion.RequisitoEquipoOSoporteConAccesoTotal(
            CaeManager.Web.Services.Autorizacion.PoliticasFichas360.RolesTipoDocumento)));
    options.AddPolicy(CaeManager.Web.Services.Autorizacion.PoliticasFichas360.Vehiculo, policy => policy
        .RequireAuthenticatedUser()
        .AddRequirements(new CaeManager.Web.Services.Autorizacion.RequisitoEquipoOSoporteConAccesoTotal(
            CaeManager.Web.Services.Autorizacion.PoliticasFichas360.RolesVehiculo)));
    options.AddPolicy(CaeManager.Web.Services.Autorizacion.PoliticasFichas360.Proyecto, policy => policy
        .RequireAuthenticatedUser()
        .AddRequirements(new CaeManager.Web.Services.Autorizacion.RequisitoEquipoOSoporteConAccesoTotal(
            CaeManager.Web.Services.Autorizacion.PoliticasFichas360.RolesProyectoYVisita)));
    options.AddPolicy(CaeManager.Web.Services.Autorizacion.PoliticasFichas360.Visita, policy => policy
        .RequireAuthenticatedUser()
        .AddRequirements(new CaeManager.Web.Services.Autorizacion.RequisitoEquipoOSoporteConAccesoTotal(
            CaeManager.Web.Services.Autorizacion.PoliticasFichas360.RolesProyectoYVisita)));

    // Cuadro de dirección: Dirección CAE, Coordinador CAE y Administrador por rol, o Sesión Privilegiada de acceso total.
    options.AddPolicy(CaeManager.Web.Services.Autorizacion.PoliticaCuadroDireccion.Nombre, policy => policy
        .RequireAuthenticatedUser()
        .AddRequirements(new CaeManager.Web.Services.Autorizacion.RequisitoEquipoOSoporteConAccesoTotal(
            CaeManager.Web.Services.Autorizacion.PoliticaCuadroDireccion.Roles)));

    // Solo los dos esquemas de clave — sin esto, el FallbackPolicy (que no fija
    // esquema) aceptaría también la cookie de Identity, y un usuario con
    // sesión de navegador podría llamar a /api/v1 sin clave.
    options.AddPolicy("ApiPublica", policy => policy
        .AddAuthenticationSchemes(
            ApiKeyAuthenticationSchemeOptions.NombreEsquema,
            ClaveIntegracionAuthenticationSchemeOptions.NombreEsquema)
        .RequireAuthenticatedUser());

    // Lo que sirve tanto a una pestaña de Hydra como a la extensión: la lista
    // de acreditaciones y «Lo he enviado». Ambos esquemas explícitos porque el
    // FallbackPolicy no fija ninguno y aceptaría solo el de por defecto.
    //
    // Con el token de extensión no hay fusión de identidades, aunque la petición
    // traiga también la cookie: ContextoExtensionMiddleware la autentica solo con
    // ese esquema y EvaluadorPoliticaExtension no vuelve a autenticar. El de la
    // cookie solo actúa en una sesión interactiva, sin token.
    options.AddPolicy(Policies.SesionOExtension, policy => policy
        .AddAuthenticationSchemes(
            ExtensionAuthenticationSchemeOptions.NombreEsquema,
            IdentityConstants.ApplicationScheme)
        .RequireAuthenticatedUser());

    // La entrega del archivo a la extensión: solo su token, nunca la cookie.
    options.AddPolicy(Policies.SoloExtension, policy => policy
        .AddAuthenticationSchemes(ExtensionAuthenticationSchemeOptions.NombreEsquema)
        .RequireAuthenticatedUser());

    // DEC-36 (REC-099): "Administrador del Tenant propietario, mediante
    // permiso específico" — el rol Administrador es necesario pero no
    // suficiente para consultar RegistroAccesoDocumentoSensible. El permiso
    // viaja como claim de sesión (ver TenantClaimsPrincipalFactory), no como
    // consulta a base en cada petición.
    options.AddPolicy(
        CaeManager.Infrastructure.Identity.Policies.ConsultarAccesoDocumentosSensibles,
        policy => policy
            .RequireRole(CaeManager.Infrastructure.Identity.Roles.Administrador)
            .RequireClaim(CaeManager.Infrastructure.Identity.TenantClaimsPrincipalFactory.TipoClaimPermisoConsultarAccesoDocumentosSensibles));
});

// Rate limiting de la API pública, por clave presentada (huella SHA-256, nunca la
// clave en claro) y, sin clave, por IP; más un techo por IP más holgado en el
// limitador global (ver LimitadorApiPublica: por qué no se parte del principal
// autenticado, que a esta altura del pipeline aún no existe). Configurables sin
// recompilar, mismo patrón que RetencionDatosOptions.
var rateLimitPorMinuto = builder.Configuration.GetValue("ApiPublica:RateLimitPorMinuto", 300);
// Nunca por debajo del cupo por clave: un techo menor haría inalcanzable el cupo de una sola clave.
var rateLimitPorMinutoPorIp = Math.Max(
    builder.Configuration.GetValue("ApiPublica:RateLimitPorMinutoPorIp", 3000), rateLimitPorMinuto);
var rateLimitTokenPorMinuto = builder.Configuration.GetValue("ApiPublica:TokenPorMinuto", 10);
// La entrega de archivos a la extensión: 30 peticiones al minuto son 15 documentos,
// más de lo que una persona pone a mano en un formulario de una plataforma CAE.
var rateLimitEntregaExtensionPorMinuto = builder.Configuration.GetValue("RateLimiting:Extension:LimitePorMinuto", 30);
var rateLimitAgenteExtensionPorMinuto = builder.Configuration.GetValue("RateLimiting:Extension:AgentePorMinuto", 60);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy(LimitadorApiPublica.Politica, httpContext =>
        LimitadorApiPublica.ParticionPorLlamante(httpContext, rateLimitPorMinuto,
            httpContext.RequestServices.GetRequiredService<IDataProtectionProvider>()));
    options.AddPolicy(LimitadorApiPublica.PoliticaToken, httpContext =>
        LimitadorApiPublica.ParticionToken(httpContext, rateLimitTokenPorMinuto));
    options.AddPolicy(LimitadorEntregaExtension.Politica, httpContext =>
        LimitadorEntregaExtension.ParticionPorUsuario(httpContext, rateLimitEntregaExtensionPorMinuto,
            httpContext.RequestServices.GetRequiredService<IDataProtectionProvider>()));
    options.AddPolicy(LimitadorAgenteExtension.Politica, httpContext =>
        LimitadorAgenteExtension.ParticionPorUsuario(httpContext, rateLimitAgenteExtensionPorMinuto,
            httpContext.RequestServices.GetRequiredService<IDataProtectionProvider>()));
    // Inicios del alta autónoma: por IP, 5 por hora y 20 por día por defecto (ver LimitadorAlta). La política lleva su
    // propio rechazo, que impide que las páginas de estado reejecuten el 429 hacia /not-found.
    options.AddPolicy<string, CaeManager.Web.Features.AltaAutonoma.Antiabuso.PoliticaLimitadorAlta>(
        CaeManager.Web.Features.AltaAutonoma.Antiabuso.LimitadorAlta.Politica);
    // Importación masiva de Empresas contratistas de Inbound (IN-34): cada envío son hasta mil altas en la misma petición.
    // 5 por minuto y usuario por defecto; la política lleva su propio rechazo, como la del alta.
    options.AddPolicy<string, PoliticaLimiteImportacionEmpresasContratistas>(ImportacionEmpresasContratistasEndpoints.PoliticaLimite);
});

// Los enums viajan por JSON como CADENA, no como número. Sin esto salían
// como el ordinal implícito de su posición en la declaración, de modo que
// insertar un valor en medio de EstadoDocumento habría cambiado en silencio
// el significado de todo lo ya entregado a los consumidores de la API. Peor:
// el mismo número significaba cosas distintas según el enum — 0 era SinCaducidad
// en EstadoDocumento y Vigente en EstadoCentro, así que quien tratara ambos
// como "estado" leía lo peor como lo mejor.
//
// El contrato era además asimétrico: los filtros de entrada (?estado=Vencido)
// siempre se han parseado por NOMBRE, así que el cliente enviaba una cadena y
// recibía un número.
//
// Ya no afecta solo a la API pública: desde el Incremento 2 del MVP1 de
// extensión de navegador (ver Project-Hydra-Negocio/tecnico/ARQUITECTURA-INTEGRACIONES.md § 14 en el
// repositorio de negocio), `/extension/acreditaciones-pendientes` también
// devuelve JSON, y esta vez sí lo consume JavaScript de verdad (el popup de
// la extensión, en extension/popup.js) — la razón de fondo de arriba sigue
// aplicando igual, con un consumidor real además de la API pública.
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.AddOpenApi("v1", options =>
{
    options.AddDocumentTransformer<ApiKeySecuritySchemeTransformer>();
});

// Rate limiting por IP sobre los POST de autenticación en /cuenta/* (login
// local, callback de Microsoft, verificación 2FA) — junto con el lockout de
// Identity, cierra el hallazgo P0-2 de Project-Hydra-Negocio/MATURITY_REVIEW.md
// (fuerza bruta sin fricción): el lockout protege cada cuenta concreta, este
// límite frena el barrido de muchas cuentas distintas desde una misma IP.
// El POST que confirma el correo del alta autónoma (/alta/verificar) tiene el
// mismo techo anónimo, en su propia partición (ver el bloque más abajo).
// Solo se limitan los POST — un GET a /cuenta/iniciar-sesion es simplemente
// cargar la página, y limitarlo también castigaba tráfico legítimo: un
// runner de CI (o un usuario real detrás de un NAT/proxy compartido) hace
// varias cargas de página desde la misma IP y se quedaba sin poder ni ver el
// formulario de login (regresión real, encontrada en los E2E de este mismo
// cambio — devolvía 429 antes de que existiera nada que enviar). El tráfico
// dentro del circuito SignalR no se limita aquí; sí sus conexiones y desconexiones
// en /_blazor (LimitadorConexionesBlazor, encadenado al final de este bloque).
// Limitador en memoria: suficiente mientras el techo sea 1
// réplica (autodocumentado en Project-Hydra-Negocio/tecnico/ARCHITECTURE.md); con multi-réplica habría que
// moverlo a un almacén compartido, igual que el resto de estado de proceso.
// Techos configurables con los mismos valores de siempre por defecto: la
// suite E2E hace logins reales en serie (cada login del Administrador son
// DOS POST anónimos: credenciales + código 2FA) y supera los 10/min desde
// 127.0.0.1 — exactamente el patrón de fuerza bruta que este límite corta,
// solo que aquí es tráfico legítimo de test. El fixture E2E sube el techo
// por variable de entorno (ver WebAppFixture); en producción no hay ninguna
// configuración y aplican los valores de siempre.
var limiteCuentaAnonimo = builder.Configuration.GetValue("RateLimiting:Cuenta:LimiteAnonimo", 10);
var limiteCuentaAutenticado = builder.Configuration.GetValue("RateLimiting:Cuenta:LimiteAutenticado", 60);
var limiteExtension = builder.Configuration.GetValue("RateLimiting:Extension:LimiteGlobalPorMinuto", 300);

builder.Services.AddRateLimiter(opciones =>
{
    opciones.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    opciones.OnRejected = LimitadorExtension.RechazarAsync;
    var limitadorGeneral = System.Threading.RateLimiting.PartitionedRateLimiter.Create<HttpContext, string>(contexto =>
    {
        // Techo por IP bajo /api/v1, delante del cupo por clave de la política ApiPublica.
        if (LimitadorApiPublica.ParticionGlobal(contexto, rateLimitPorMinutoPorIp) is { } particionApi)
            return particionApi;

        if (LimitadorExtension.ParticionGlobal(contexto, limiteExtension,
            contexto.RequestServices.GetRequiredService<IDataProtectionProvider>()) is { } particionExtension)
            return particionExtension;

        var esPostDeCuenta = HttpMethods.IsPost(contexto.Request.Method)
            && contexto.Request.Path.StartsWithSegments("/cuenta");

        // El POST anónimo que confirma el correo del alta autónoma abre conexión con contexto firmado y bloquea una fila
        // por cada intento: mismo techo por IP que los POST anónimos de /cuenta, en su propia partición para no gastar
        // el cupo del inicio de sesión. Adivinar el token (256 bits) no es el riesgo; martillear la base sí.
        if (CaeManager.Web.Features.AltaAutonoma.Antiabuso.LimitadorAlta.ParticionVerificar(contexto, limiteCuentaAnonimo)
            is { } particionVerificarAlta)
            return particionVerificarAlta;

        // El paso Empresa del alta consulta la base al pintarse y al enviarse: mismo techo por IP, en su propia partición
        // y fuera de la política «alta», que cuenta los inicios del alta y no debe gastarse en este paso.
        if (CaeManager.Web.Features.AltaAutonoma.Antiabuso.LimitadorAlta.ParticionOrganizacion(contexto, limiteCuentaAnonimo)
            is { } particionOrganizacionAlta)
            return particionOrganizacionAlta;

        if (!esPostDeCuenta)
            return System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("sin-limite");

        // Con sesión iniciada (cambio de Delegated Workspace vía
        // /cuenta/cliente-activo, cerrar sesión) el margen es holgado — el
        // objetivo son los anónimos que martillean el login.
        var limite = contexto.User.Identity?.IsAuthenticated == true ? limiteCuentaAutenticado : limiteCuentaAnonimo;

        // La IP real ya está resuelta: UseForwardedHeaders corre al principio
        // del pipeline (ver más abajo) y el middleware de rate limiting actúa
        // después, por petición. Este, el techo por IP de /api/v1 y los
        // limitadores de la extensión leen la
        // IP del cliente —no la registra la auditoría, ni los accesos
        // sensibles, ni los logs—, así que es también el único alcance de lo
        // que se perdería si esa IP fuese falsificable: ver
        // CabecerasDeProxyDeBorde para de qué depende que sea auténtica.
        var ip = contexto.Connection.RemoteIpAddress?.ToString() ?? "desconocida";

        return System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
            $"{limite}:{ip}",
            _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
            {
                PermitLimit = limite,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });
    });

    // Conexiones de Blazor Server en /_blazor (OWASP API4:2023): conexiones nuevas y
    // desconexiones por minuto y peticiones de transporte abiertas a la vez, por usuario
    // o por IP. El limitador general devuelve sin-limite para /_blazor; este actúa ahí.
    opciones.GlobalLimiter = System.Threading.RateLimiting.PartitionedRateLimiter.CreateChained(
        limitadorGeneral, LimitadorConexionesBlazor.Crear());
});

// Formulario «Pedir una demo» de la web pública talveg.es: CORS solo para
// sus dos orígenes, límite por IP y cupo global de correos (ver
// SolicitudDemoEndpoints, con cada control y su requisito ASVS).
builder.Services.AddSolicitudDemo(builder.Configuration);

// CircuitOptions explícitas (ADR-008 en Project-Hydra-Negocio, Horizonte 2.1
// del plan macro) — hasta esta medición la app corría con los defaults de
// ASP.NET Core sin examinarlos. El VPS de producción (Hetzner CX22: 2 vCPU,
// ~3.7 GB, ~2.8 GB disponibles, Postgres compartiendo la misma máquina) no
// tiene margen de RAM que sobre; los defaults de .NET 10 están pensados para
// un despliegue genérico, no para este presupuesto concreto.
//
// Medido con tools/CargaCircuitos (harness de Playwright, no incluido en
// CaeManager.slnx — ver ese proyecto): hasta 160 circuitos concurrentes
// reales (login + interacción sostenida sobre /documentos) sin errores, con
// ~1.8 MB de RAM marginal por circuito — la memoria no es el recurso que se
// agota a esta escala, muy por debajo de los "10 usuarios concurrentes
// iniciales, con crecimiento moderado" de Project-Hydra-Negocio/tecnico/ARCHITECTURE.md. El ajuste de abajo
// no reacciona a un problema medido; es gestión preventiva de un presupuesto
// de RAM ajustado:
// PersistedCircuitInMemoryMaxRetained (novedad de .NET 10, estado persistido
// de componentes para reconexión) viene en 1000 por defecto — a ~1.8 MB por
// circuito eso es un peor caso de más de 1.5 GB solo de circuitos persistidos,
// más de la mitad del presupuesto disponible del VPS. Se acota al mismo orden
// de magnitud que el techo medido, con margen. DisconnectedCircuitMaxRetained
// se reduce a la mitad por el mismo motivo (circuitos desconectados
// acumulados por usuarios que cierran el portátil sin salir). El resto de
// valores se deja en su default documentado — no hay evidencia de esta
// medición que justifique tocarlos.
//
// Configurables (mismo patrón que RateLimiting:Cuenta:* más arriba) para
// poder ajustarlos en producción sin recompilar si la telemetría real (una
// vez haya observabilidad, ver Project-Hydra-Negocio/tecnico/RUNBOOK-HORIZONTE-0.md § 0.3) apunta a otro
// número.
//
// Los valores viven en OpcionesCircuitosBlazor, que fija también los límites del hub
// (mensaje recibido de 32 KB, una invocación a la vez por conexión SignalR, un solo circuito
// enlazado por conexión con FiltroUnCircuitoPorConexion) y cuyo test impide relajarlos sin
// tocarlo (OWASP API4:2023).
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents(opcionesCircuito =>
        CaeManager.Web.Services.OpcionesCircuitosBlazor.ConfigurarCircuito(opcionesCircuito, builder.Configuration))
    .AddHubOptions(CaeManager.Web.Services.OpcionesCircuitosBlazor.ConfigurarHub);

// "Circuitos activos" (Horizonte 2.3, ver Observabilidad.CircuitosActivos):
// singleton porque no guarda estado por circuito, solo cuenta — compone con
// las CircuitOptions de arriba, es la señal real de cuándo ese ajuste deja
// de bastar (umbral de la multi-réplica, ADR-008 § 2.1).
builder.Services.AddSingleton<CircuitHandler, CaeManager.Web.Services.MetricasCircuitHandler>();

// Sustituye al ServerAuthenticationStateProvider que registra
// AddInteractiveServerComponents: sin él, el circuito conserva el principal de
// cuando se conectó hasta que se cierra. Ver ProveedorAutenticacionRevalidada.
builder.Services.AddScoped<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider,
    CaeManager.Web.Services.ProveedorAutenticacionRevalidada>();

// Revalidación de lectura dentro de un circuito ya abierto (hallazgo del
// Módulo 9, auditoría 2026-08-30) — Scoped a propósito, a diferencia del
// handler de arriba: necesita los servicios scoped del propio circuito (ver
// CaeManager.Web.Services.RevalidacionCircuitoActivoHandler).
builder.Services.AddScoped<CircuitHandler, CaeManager.Web.Services.RevalidacionCircuitoActivoHandler>();

// Con qué alcance se pintó cada circuito y la comprobación antes de releer sin que la persona lo pida (avisos y relojes).
// El handler guarda la huella inicial, después de que el de arriba fije la selección del circuito.
builder.Services.AddScoped<CaeManager.Web.Services.ILectorHuellaDeAlcance, CaeManager.Web.Services.LectorHuellaDeAlcance>();
builder.Services.AddScoped<CaeManager.Web.Services.CoordinadorDeRelectura>();
builder.Services.AddScoped<CircuitHandler, CaeManager.Web.Services.HuellaDelCircuitoHandler>();

// Criterio observable de "el circuito ya se cerró", que MainLayout necesita
// para no confundir un circuito muerto (nadie ve la página) con uno vivo (no
// aplicar el guard sería fallar abierto). Scoped por la misma razón que el de
// arriba: el scope de DI es el del circuito. Se registra dos veces sobre LA
// MISMA instancia — como servicio inyectable y como CircuitHandler, que es
// quien recibe la llamada del framework: dos AddScoped independientes darían
// dos instancias, y el componente inyectaría la que nadie marca.
builder.Services.AddScoped<CaeManager.Web.Services.EstadoDelCircuito>();
builder.Services.AddScoped<CircuitHandler>(sp => sp.GetRequiredService<CaeManager.Web.Services.EstadoDelCircuito>());

// Cierra la PuertaAccesoDatos del circuito y espera a la consulta en vuelo
// ANTES de que el framework disponga el scope (y con él el DbContext y su
// conexión). Sin esto, un cierre a mitad de una consulta corrompe el protocolo
// de la conexión y la deja en el pool: ver la clase.
builder.Services.AddScoped<CircuitHandler, CaeManager.Web.Services.LiberacionDeAccesoADatosAlCerrarCircuito>();

// Cupos del limitador de /_blazor (LimitadorConexionesBlazor, encadenado al limitador
// global): cifras y motivo en OpcionesLimitadorBlazor, configurables en RateLimiting:Blazor.
builder.Services.AddOptions<CaeManager.Web.Services.OpcionesLimitadorBlazor>()
    .Bind(builder.Configuration.GetSection(CaeManager.Web.Services.OpcionesLimitadorBlazor.Seccion))
    .Validate(o => o.SonValidas())
    .ValidateOnStart();

// Coste de cada carga (pieza 0.1 del plan de rendimiento): cabecera Server-Timing en las respuestas SSR
// de página. Apagado por defecto; ver OpcionesServerTiming. Las cargas dentro del circuito interactivo
// aún no se miden (issue #2136).
builder.Services.Configure<CaeManager.Web.Services.OpcionesServerTiming>(
    builder.Configuration.GetSection(CaeManager.Web.Services.OpcionesServerTiming.Seccion));

// Health check real (P0-5 de Project-Hydra-Negocio/MATURITY_REVIEW.md): /salud
// respondía "ok" incondicional — con PostgreSQL caído seguía dando 200 y
// cualquier uptime check externo veía un servicio sano que no podía servir
// ni el login. Ahora ejecuta un SELECT 1 contra la base de datos: 200
// "Healthy" solo si el proceso vive Y la BD responde. Sigue siendo anónimo
// y barato a propósito (es lo que sondea el healthcheck de Docker Compose y
// el uptime check externo — ver deploy/local/docker-compose.produccion.yml).
//
// Con la identidad del TRÁFICO (P0-2, plan de madurez 2026-09-24), no con
// CaeManagerDb: el contenedor "app" de staging y producción ya no recibe la
// credencial del rol propietario —solo el "migrador" la tiene—, y /salud
// responde por la conexión que de verdad sirve las peticiones. Misma función
// que decide la conexión del DbContext inyectado, así que en desarrollo sin
// CaeManagerDbRuntime sigue siendo CaeManagerDb.
builder.Services.AddHealthChecks()
    .AddNpgSql(
        sp => InfrastructureServiceCollectionExtensions.ResolverCadenaDeTrafico(builder.Configuration, builder.Environment),
        name: "postgresql")
    // P6: clave del contexto RLS firmado. Desde «contraer», Unhealthy sin clave
    // descifrable y Degraded si caduca pronto (ver ClaveContextoRlsHealthCheck).
    .Add(new Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckRegistration(
        "contexto-rls-clave",
        sp => new CaeManager.Infrastructure.Persistence.ContextoRls.ClaveContextoRlsHealthCheck(
            () => InfrastructureServiceCollectionExtensions.ResolverCadenaDeTrafico(builder.Configuration, builder.Environment),
            sp.GetRequiredService<IDataProtectionProvider>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            sp.GetRequiredService<ILogger<CaeManager.Infrastructure.Persistence.ContextoRls.ClaveContextoRlsHealthCheck>>()),
        failureStatus: null,
        tags: null))
    // M-43: plantilla CAE completa sin configurar = Degraded (200), nunca Unhealthy: no impide servir.
    .AddCheck<CaeManager.Infrastructure.Importacion.PlantillaCaeCompletaHealthCheck>("plantilla-cae-completa");

// El nombre comercial se resuelve una sola vez, antes de que nada lo pinte.
// Sin configuración se queda en el histórico; ver CaeManager.Application.Common.Marca.
CaeManager.Application.Common.Marca.Configurar(builder.Configuration["Marca:Nombre"]);

var app = builder.Build();

// S-C-3: la cuota se construye al arrancar, no en la primera Subida múltiple, para que los
// temporales que dejó un proceso caído se borren ya y una raíz no escribible falle aquí.
app.Services.GetRequiredService<CaeManager.Web.Documentos.CuotaSubidaMasiva>();

// Mantenimiento manual: misma identidad administrativa que los modos vecinos,
// sin migraciones, siembra ni Kestrel. Ejecutar con la aplicación detenida.
if (args.Contains(CaeManager.Infrastructure.FileStorage.ReparacionAdjuntosTemporales.Argumento))
{
    try
    {
        var aplicar = CaeManager.Infrastructure.FileStorage.ReparacionAdjuntosTemporales.Aplicar(args);
        using var scopeReparacion = app.Services.CreateScope();
        await using var contextoReparacion = scopeReparacion.ServiceProvider
            .GetRequiredService<FabricaContextoDeBootstrap>().Crear(reintentar: false);
        var opcionesAlmacen = scopeReparacion.ServiceProvider
            .GetRequiredService<Microsoft.Extensions.Options.IOptions<CaeManager.Infrastructure.FileStorage.DiskFileStorageServiceOptions>>().Value;
        var raizAlmacen = Path.IsPathRooted(opcionesAlmacen.Ruta)
            ? opcionesAlmacen.Ruta : Path.Combine(app.Environment.ContentRootPath, opcionesAlmacen.Ruta);
        var registroReparacion = scopeReparacion.ServiceProvider
            .GetRequiredService<ILogger<CaeManager.Infrastructure.FileStorage.ReparacionAdjuntosTemporales>>();
        var resultados = await CaeManager.Infrastructure.FileStorage.ReparacionAdjuntosTemporales
            .Crear(scopeReparacion.ServiceProvider, contextoReparacion, registroReparacion)
            .EjecutarAsync(raizAlmacen, aplicar);
        foreach (var resultado in resultados)
            Console.WriteLine($"{(aplicar ? "Aplicado" : "Simulación")}: {resultado.RutaAnterior} -> {resultado.RutaNueva}; existe={resultado.ExisteEnDisco}; destinoOcupado={resultado.DestinoOcupado}; extensionRecuperada={resultado.ExtensionRecuperada}");
        Console.WriteLine($"{resultados.Count} adjuntos definitivos con nombre temporal.");
    }
    catch (Exception ex)
    {
        app.Logger.LogError("Reparación de adjuntos temporales fallida. {Diagnostico}", DiagnosticoExcepcion.Describir(ex));
        Environment.ExitCode = 1;
    }
    finally
    {
        await app.DisposeAsync();
    }
    return;
}

// Modo dedicado para un paso de "pre-deploy" (ver Project-Hydra-Negocio/tecnico/DEPLOY.md § 4 — P2 #22 de
// Project-Hydra-Negocio/MATURITY_REVIEW.md, una de las tres cosas que desbloquean
// multi-réplica): aplica las migraciones pendientes y termina, sin levantar
// Kestrel ni sembrar datos. Así el esquema se cierra una única vez, antes de
// que arranque ninguna réplica del proceso web — no N réplicas compitiendo
// por aplicar DDL a la vez en cada redeploy/reinicio.
//
// Fue el comando del servicio "migrador" de docker-compose.produccion.yml y
// docker-compose.staging.yml desde REC-017/P39 hasta P0-2, que lo sustituyó
// por --preparar-arranque (migrar Y sembrar, ver debajo). Sigue disponible
// para quien solo quiera el esquema.
if (args.Contains("--migrate-only"))
{
    using (var scopeMigracion = app.Services.CreateScope())
        await MigrarBaseDeDatosAsync(app.Configuration, scopeMigracion.ServiceProvider);

    // Liberar el host vacía el logger de Serilog (y con él el lote hacia Seq)
    // antes de salir: sin Kestrel, nada más lo hace (P1-M3).
    await app.DisposeAsync();
    return;
}

// Modo del servicio "migrador" de staging y producción desde P0-2 (plan de
// madurez 2026-09-24): hace TODO lo que el arranque normal hace con la base
// —migrar y sembrar, en el mismo orden— y termina sin levantar Kestrel. Existe
// porque los seeders administrativos (IdentitySeeder, el backfill de asignaciones
// y el catálogo inicial de plantillas de respuesta,
// ver FabricaContextoDeBootstrap) necesitan la identidad del rol propietario, y
// mientras la siembra corría en "app" ese contenedor tenía que recibir la
// credencial del superusuario postgres durante toda su vida. Con este modo, esa
// credencial vive solo en el contenedor de un solo uso; "app" arranca con
// Siembra:AlArrancar=false y Migraciones:AlArrancar=false y no la recibe
// (deploy/ci-deploy-secretos.tests.sh lo vigila). La lógica es la del bloque
// `using (var scope …)` de más abajo, no una copia: ahí se ramifica.
var prepararArranque = args.Contains("--preparar-arranque");

// Modo administrativo explícito para retirar por completo un tenant de demo
// (ver RetiradaTenantDemoService, motivado por el incidente de siembra
// parcial del 2026-08-28): tenant, usuarios y toda fila tenant-scoped, fuera
// del arranque normal — nunca corre sola, exige el TenantId exacto como
// argumento y termina el proceso sin levantar Kestrel, mismo patrón que
// --migrate-only. RetiradaTenantDemoService se niega a tocar cualquier
// tenant que no esté en su allowlist de nombres de demo conocidos, empezando
// por el de plataforma — ese rechazo es la garantía real, no esta capa de
// entrada.
//
// En staging y producción se lanza con el servicio "migrador", no con "app"
// (`docker compose run --rm migrador --retirar-tenant-demo <TenantId>`): desde
// P0-2 es el único contenedor que recibe CaeManagerDb. Igual para
// --retirar-demo-direccion, más abajo.
//
// Identidad de BOOTSTRAP (FabricaContextoDeBootstrap), no el contexto
// inyectado: igual que AsignacionesOperativasBackfillSeeder, la retirada es
// cross-tenant por naturaleza — tiene que ver y borrar los dos catálogos
// globales de asignación operativa (ver RetiradaTenantDemoService) tanto por
// la posición de propietario como por la de operador, y su política RLS
// (posicion_en_la_asignacion) solo deja ver el lado operador bajo la
// coordenada de tenant de origen del usuario autenticado — una coordenada que
// no existe en un proceso administrativo sin sesión. Bajo el rol restringido,
// un tenant que retira siendo operador de la cartera de otro (p. ej. ArcoSPA,
// la Consultora) dejaría esas filas huérfanas sin que ningún error lo
// avisara — RLS no falla, solo no muestra. Medido: la primera versión de este
// dispatch usaba el contexto inyectado y ese hueco pasó sin detectarse hasta
// ejercitar la retirada de la Consultora de verdad.
//
// VALIDA PRIMERO, ELEVA DESPUÉS — con el contexto inyectado (rol
// restringido), NO con el de bootstrap. Este comando corre con identidad de
// propietario de base de datos y bypassa RLS por diseño: mientras la
// allowlist no haya confirmado que el TenantId es retirable, el proceso no
// tiene por qué tener en la mano una conexión capaz de tocar cualquier fila
// de cualquier tenant. RetiradaTenantDemoService.ValidarTenantRetirableAsync
// exige el contexto normal y devuelve el Tenant ya validado — la firma de
// RetirarAsync exige ESE Tenant, no un Guid suelto, así que no hay forma de
// llegar a FabricaContextoDeBootstrap.Crear() sin haber validado antes.
if (args.Contains("--retirar-tenant-demo"))
{
    var indiceArgumento = Array.IndexOf(args, "--retirar-tenant-demo");
    if (indiceArgumento < 0 || indiceArgumento + 1 >= args.Length ||
        !Guid.TryParse(args[indiceArgumento + 1], out var tenantIdARetirar))
    {
        Console.Error.WriteLine("Uso: --retirar-tenant-demo <TenantId guid> — falta el argumento o no es un Guid válido.");
        Environment.ExitCode = 1;
        return;
    }

    using var scopeRetirada = app.Services.CreateScope();
    var loggerRetirada = scopeRetirada.ServiceProvider.GetRequiredService<ILogger<Program>>();

    try
    {
        // Paso 1 — identidad NO privilegiada.
        var dbContextNoPrivilegiado = scopeRetirada.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var tenantValidado = await RetiradaTenantDemoService.ValidarTenantRetirableAsync(dbContextNoPrivilegiado, tenantIdARetirar);

        // Paso 2 — solo aquí, con el tenant ya validado, se eleva.
        await using var dbContextRetirada = scopeRetirada.ServiceProvider
            .GetRequiredService<CaeManager.Infrastructure.Persistence.FabricaContextoDeBootstrap>()
            .Crear();

        var resultado = await RetiradaTenantDemoService.RetirarAsync(dbContextRetirada, tenantValidado, loggerRetirada);
        Console.WriteLine(
            $"Retirado: '{resultado.NombreTenant}' ({resultado.TenantId}) — " +
            $"{resultado.FilasBorradas} filas tenant-scoped, {resultado.UsuariosBorrados} usuarios.");
    }
    catch (InvalidOperationException ex)
    {
        Console.Error.WriteLine($"Retirada rechazada: {ex.Message}");
        Environment.ExitCode = 1;
    }

    return;
}

// Siembra administrativa de la demo a dirección en un entorno real: SOLO desde
// este modo de CLI, nunca en el arranque normal (SiembraDemoDireccionSoloDesdeElModoCliTests
// lo vigila). Falla cerrada antes de escribir (ver SiembraDemoDireccionAdministrativa):
// exige el entorno confirmado a mano, un dominio de correo propio y un directorio
// de credenciales en tmpfs. NO imprime ni registra contraseñas: van solo al fichero.
if (args.Contains(SiembraDemoDireccionAdministrativa.ArgumentoSembrar))
{
    using var scopeSiembra = app.Services.CreateScope();
    var loggerSiembra = scopeSiembra.ServiceProvider.GetRequiredService<ILogger<Program>>();
    // Sin recálculo en línea del estado materializado; cada Tenant sembrado va entero a la cola al terminar.
    var sinRecalculoSiembra = CaeManager.Application.EstadoMaterializado.AmbitoSinRecalculoEstado.Abrir(
        SiembraDemoDireccionAdministrativa.ArgumentoSembrar);

    try
    {
        var resultadoSiembra = await SiembraDemoDireccionAdministrativa.SembrarAsync(
            scopeSiembra.ServiceProvider.GetRequiredService<CaeManagerDbContext>(),
            scopeSiembra.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
            app.Configuration, app.Environment,
            SiembraDemoDireccionAdministrativa.LeerOpciones(app.Configuration), loggerSiembra);

        Console.WriteLine($"Sembrado en {app.Environment.EnvironmentName}: {resultadoSiembra.Tenants.Count} Tenants.");
        foreach (var (nombreTenant, idTenant) in resultadoSiembra.Tenants)
            Console.WriteLine($"  Tenant {idTenant}  {nombreTenant}");
        foreach (var cuenta in resultadoSiembra.Cuentas)
            Console.WriteLine($"  Cuenta {cuenta.Id}  {cuenta.Email}  {cuenta.Rol}  contraseña en el fichero: {(cuenta.ContrasenaEntregada ? "sí" : "no (ya existía)")}");
        Console.WriteLine($"Credenciales: {resultadoSiembra.FicheroCredenciales} (entregar y destruir).");
    }
    catch (InvalidOperationException ex)
    {
        Console.Error.WriteLine($"Siembra rechazada: {ex.Message}");
        Environment.ExitCode = 1;
    }
    finally
    {
        await CaeManager.Infrastructure.EstadoMaterializado.EncoladoTrasAmbitoSinRecalculo.CerrarYEncolarAsync(
            sinRecalculoSiembra, app.Services.GetRequiredService<IServiceScopeFactory>(), loggerSiembra);
    }

    return;
}

// Retirada completa del lote de la siembra administrativa (los siete Tenants, con
// su marcador de demo): mismo patrón de dos pasos que --retirar-tenant-demo
// (valida TODO con identidad no privilegiada, eleva solo después).
if (args.Contains(SiembraDemoDireccionAdministrativa.ArgumentoRetirar))
{
    using var scopeRetiradaLote = app.Services.CreateScope();
    var loggerRetiradaLote = scopeRetiradaLote.ServiceProvider.GetRequiredService<ILogger<Program>>();

    try
    {
        var retirados = await SiembraDemoDireccionAdministrativa.RetirarLoteAsync(
            scopeRetiradaLote.ServiceProvider.GetRequiredService<CaeManagerDbContext>(),
            () => scopeRetiradaLote.ServiceProvider
                .GetRequiredService<CaeManager.Infrastructure.Persistence.FabricaContextoDeBootstrap>().Crear(),
            loggerRetiradaLote);

        foreach (var retirado in retirados)
            Console.WriteLine(
                $"Retirado: '{retirado.NombreTenant}' ({retirado.TenantId}) — " +
                $"{retirado.FilasBorradas} filas tenant-scoped, {retirado.UsuariosBorrados} usuarios.");
        if (retirados.Count == 0) Console.WriteLine("No hay ningún Tenant del lote: nada que retirar.");
    }
    catch (InvalidOperationException ex)
    {
        Console.Error.WriteLine($"Retirada rechazada: {ex.Message}");
        Environment.ExitCode = 1;
    }

    return;
}

// Siembra administrativa del piloto Outbound en un servidor que arranca como Production
// (staging): SOLO desde este modo de CLI, nunca en el arranque normal
// (PilotoOutboundSoloDesdeElModoCliTests lo vigila). Falla cerrada antes de escribir (ver
// PilotoOutboundAdministrativa): exige el entorno confirmado a mano, un dominio de correo
// propio, la fecha de la demostración y un directorio de credenciales en tmpfs, y se niega
// con DatosPrueba:Activo. Si un Tenant propietario lleva datos sembrados por otra versión
// de la siembra, también se niega, sin escribir en ninguno: ese lote se retira antes. NO
// imprime ni registra contraseñas: van solo al fichero. Al terminar mide el lote con la
// autoverificación y sale con 1 si la matriz no cuadra; con 1 también si se niega o falla.
//
// Se lanza con el servicio "migrador": entre la siembra y la autoverificación ejecuta el
// backfill de asignaciones del arranque, que pide la identidad de bootstrap.
if (args.Contains(PilotoOutboundAdministrativa.ArgumentoSembrar))
{
    using var scopeSiembraPiloto = app.Services.CreateScope();
    var serviciosSiembraPiloto = scopeSiembraPiloto.ServiceProvider;
    // Sin recálculo en línea del estado materializado; cada Tenant sembrado va entero a la cola al terminar.
    var sinRecalculoPiloto = CaeManager.Application.EstadoMaterializado.AmbitoSinRecalculoEstado.Abrir(
        PilotoOutboundAdministrativa.ArgumentoSembrar);

    try
    {
        var resultadoPiloto = await PilotoOutboundAdministrativa.SembrarAsync(
            serviciosSiembraPiloto.GetRequiredService<CaeManagerDbContext>(),
            () => serviciosSiembraPiloto
                .GetRequiredService<CaeManager.Infrastructure.Persistence.FabricaContextoDeBootstrap>().Crear(),
            serviciosSiembraPiloto.GetRequiredService<UserManager<ApplicationUser>>(),
            serviciosSiembraPiloto.GetRequiredService<IUserStore<ApplicationUser>>(),
            serviciosSiembraPiloto.GetRequiredService<CaeManager.Application.Common.IFileStorageService>(),
            app.Services.GetRequiredService<IServiceScopeFactory>(),
            app.Configuration, app.Environment,
            PilotoOutboundAdministrativa.LeerOpciones(app.Configuration),
            serviciosSiembraPiloto.GetRequiredService<ILogger<Program>>());

        Environment.ExitCode = PilotoOutboundAdministrativa.Informar(
            resultadoPiloto, app.Environment.EnvironmentName, Console.Out, Console.Error);
    }
    // Cualquier excepción, no solo los rechazos previstos: un fallo de disco o de base de datos a
    // mitad también tiene que salir con código distinto de cero y diciendo cómo reanudar. Solo el
    // tipo y el mensaje: la traza y los datos de la excepción no se imprimen.
    catch (Exception ex)
    {
        Console.Error.WriteLine(PilotoOutboundAdministrativa.MensajeDeInterrupcion(ex));
        Environment.ExitCode = 1;
    }
    finally
    {
        await CaeManager.Infrastructure.EstadoMaterializado.EncoladoTrasAmbitoSinRecalculo.CerrarYEncolarAsync(
            sinRecalculoPiloto, app.Services.GetRequiredService<IServiceScopeFactory>(),
            serviciosSiembraPiloto.GetRequiredService<ILogger<Program>>());
    }

    return;
}

// Siembra administrativa de la demo Inbound en un servidor que arranca como Production
// (staging): el mismo lote que InboundDemoSeeder y LineaInboundDemoSeeder siembran en
// Development (el Tenant TCE de Logística Delta Sur S.A., con su línea Inbound, y los tres
// Tenants TEC), sin CredencialesDemo: una contraseña aleatoria por cuenta, solo en un fichero
// del directorio de credenciales (tmpfs). Exige InboundDemo:ConfirmarEntorno igual al entorno,
// InboundDemo:FechaDemostracion, un dominio propio y DatosPrueba apagado; el catálogo se copia
// sin los tipos de documento de salud, salvo el certificado de aptitud (D7). No envía correo. Sale con 1 si se niega, si falla
// o si la autoverificación no cuadra. Se lanza con el servicio "migrador": la línea Inbound y
// el backfill de asignaciones piden la identidad de bootstrap.
if (args.Contains(InboundDemoAdministrativa.ArgumentoSembrar))
{
    using var scopeSiembraInbound = app.Services.CreateScope();
    var serviciosSiembraInbound = scopeSiembraInbound.ServiceProvider;
    // Sin recálculo en línea del estado materializado; cada Tenant sembrado va entero a la cola al terminar.
    var sinRecalculoInbound = CaeManager.Application.EstadoMaterializado.AmbitoSinRecalculoEstado.Abrir(
        InboundDemoAdministrativa.ArgumentoSembrar);

    try
    {
        // Las piezas (contexto de tráfico, fábrica del de bootstrap, gestores de Identity, almacén) las resuelve la
        // siembra de este ámbito: la capa Web no nombra los gestores de Identity.
        var resultadoInbound = await InboundDemoAdministrativa.SembrarAsync(
            serviciosSiembraInbound, app.Configuration, app.Environment,
            InboundDemoAdministrativa.LeerOpciones(app.Configuration),
            serviciosSiembraInbound.GetRequiredService<ILogger<Program>>());

        Environment.ExitCode = InboundDemoAdministrativa.Informar(
            resultadoInbound, app.Environment.EnvironmentName, Console.Out, Console.Error);
    }
    // Cualquier excepción, con su tipo y su mensaje y sin la traza, como en el piloto Outbound.
    catch (Exception ex)
    {
        Console.Error.WriteLine(InboundDemoAdministrativa.MensajeDeInterrupcion(ex));
        Environment.ExitCode = 1;
    }
    finally
    {
        await CaeManager.Infrastructure.EstadoMaterializado.EncoladoTrasAmbitoSinRecalculo.CerrarYEncolarAsync(
            sinRecalculoInbound, app.Services.GetRequiredService<IServiceScopeFactory>(),
            serviciosSiembraInbound.GetRequiredService<ILogger<Program>>());
    }

    return;
}

// Lo que le falta al lote de staging de --sembrar-demo-inbound para el recorrido de portería: el
// Usuario de portería del Tenant TCE (contraseña aleatoria solo en un fichero del directorio de
// credenciales, tmpfs) con su Centro, las evidencias Aceptadas de Laura Gimeno y Javier Lasheras y
// de su Empresa contratista, y sus credenciales. Solo añade: no actualiza ni borra nada, y una
// segunda ejecución no escribe. Exige InboundCredencialesDemo:ConfirmarEntorno igual al entorno, el
// dominio del lote y DatosPrueba apagado. No envía correo. Sale con 1 si se niega, si falla o si la
// autoverificación no cuadra.
if (args.Contains(CredencialesDemoInboundAdministrativa.ArgumentoEmitir))
{
    using var scopeCredencialesInbound = app.Services.CreateScope();
    var serviciosCredencialesInbound = scopeCredencialesInbound.ServiceProvider;

    try
    {
        var resultadoCredencialesInbound = await CredencialesDemoInboundAdministrativa.EmitirAsync(
            serviciosCredencialesInbound, app.Configuration, app.Environment,
            CredencialesDemoInboundAdministrativa.LeerOpciones(app.Configuration),
            serviciosCredencialesInbound.GetRequiredService<ILogger<Program>>());

        Environment.ExitCode = CredencialesDemoInboundAdministrativa.Informar(
            resultadoCredencialesInbound, app.Environment.EnvironmentName, Console.Out, Console.Error);
    }
    // Cualquier excepción, con su tipo y su mensaje y sin la traza, como en la siembra Inbound.
    catch (Exception ex)
    {
        Console.Error.WriteLine(CredencialesDemoInboundAdministrativa.MensajeDeInterrupcion(ex));
        Environment.ExitCode = 1;
    }

    return;
}

// Retirada completa de la siembra del piloto Outbound (sus Tenants, con marcador de
// demo, y los ficheros que sus filas nombran en el almacén): mismo patrón de dos pasos que --retirar-demo-direccion,
// más la misma confirmación de entorno que su siembra. Cada Tenant se anuncia en cuanto se
// borra, no al final: un fallo a mitad deja en la salida qué se retiró ya, y la orden se repite.
if (args.Contains(PilotoOutboundRetirada.Argumento))
{
    using var scopeRetiradaPiloto = app.Services.CreateScope();
    var loggerRetiradaPiloto = scopeRetiradaPiloto.ServiceProvider.GetRequiredService<ILogger<Program>>();

    try
    {
        var retirados = await PilotoOutboundRetirada.RetirarLoteConfirmadoAsync(
            app.Configuration, app.Environment,
            scopeRetiradaPiloto.ServiceProvider.GetRequiredService<CaeManagerDbContext>(),
            () => scopeRetiradaPiloto.ServiceProvider
                .GetRequiredService<CaeManager.Infrastructure.Persistence.FabricaContextoDeBootstrap>().Crear(),
            scopeRetiradaPiloto.ServiceProvider.GetRequiredService<CaeManager.Application.Common.IFileStorageService>(),
            loggerRetiradaPiloto,
            retirado => Console.WriteLine(
                $"Retirado: '{retirado.NombreTenant}' ({retirado.TenantId}) — " +
                $"{retirado.FilasBorradas} filas tenant-scoped, {retirado.UsuariosBorrados} usuarios."));

        Console.WriteLine(retirados.Count == 0
            ? "No hay ningún Tenant del piloto: nada que retirar."
            : $"Retirada del piloto Outbound completa: {retirados.Count} Tenants.");
    }
    // Cualquier excepción, igual que en la siembra: lo ya anunciado con «Retirado:» está borrado.
    catch (Exception ex)
    {
        Console.Error.WriteLine(PilotoOutboundRetirada.MensajeDeInterrupcion(ex));
        Environment.ExitCode = 1;
    }

    return;
}

// Exportación completa de los datos de UN Tenant propietario (devolución al terminar el contrato):
// `--exportar-tenant <TenantId> --solicitante <correo> --destino <ruta.zip>`. Solo desde este modo
// de CLI, nunca en el arranque normal. Lee con el contexto INYECTADO —rol restringido, bajo RLS— y
// nunca con FabricaContextoDeBootstrap: ExportacionCompletaTenant se niega si esa identidad puede
// saltarse RLS, exige que el solicitante sea un Actor de Plataforma TALVEG con concesión AdminPlataforma vigente
// sobre ese Tenant y audita la exportación en él antes de escribir. El zip va cifrado con AES-256 y
// la contraseña, aleatoria y nunca aceptada como argumento, solo se muestra por consola al terminar:
// ejecuta con `docker compose run --rm`, para que el contenedor y su salida no se queden. Se lanza con el servicio "app" (el que recibe
// CaeManagerDbRuntime) y un --destino en un volumen montado; el fichero no puede existir antes, y
// si la exportación falla a mitad se borra: un zip incompleto no se entrega.
if (args.Contains(CaeManager.Infrastructure.Exportacion.ExportacionCompletaTenant.Argumento))
{
    static string? ValorDe(string[] argumentos, string nombre)
    {
        var indice = Array.IndexOf(argumentos, nombre);
        return indice >= 0 && indice + 1 < argumentos.Length ? argumentos[indice + 1] : null;
    }

    var tenantAExportar = ValorDe(args, CaeManager.Infrastructure.Exportacion.ExportacionCompletaTenant.Argumento);
    var solicitante = ValorDe(args, CaeManager.Infrastructure.Exportacion.ExportacionCompletaTenant.ArgumentoSolicitante);
    var destinoExportacion = ValorDe(args, CaeManager.Infrastructure.Exportacion.ExportacionCompletaTenant.ArgumentoDestino);
    if (!Guid.TryParse(tenantAExportar, out var tenantIdAExportar) ||
        string.IsNullOrWhiteSpace(solicitante) || string.IsNullOrWhiteSpace(destinoExportacion))
    {
        Console.Error.WriteLine(CaeManager.Infrastructure.Exportacion.ExportacionCompletaTenant.Uso);
        Environment.ExitCode = 1;
        return;
    }

    using var scopeExportacion = app.Services.CreateScope();
    var rutaExportacion = Path.GetFullPath(destinoExportacion);
    var creado = false;
    var contrasenaExportacion = CaeManager.Application.Exportacion.ArchivoExportacion.GenerarContrasena();
    try
    {
        CaeManager.Infrastructure.Exportacion.ExportacionCompletaTenant.Resultado resultadoExportacion;
        // S-B-2: el zip contiene todos los datos del Tenant propietario; en Unix se crea
        // 0600 (solo su dueño), no con el umask por defecto. En Windows la propiedad no
        // se admite y no se toca (los permisos los fija la ACL heredada del directorio).
        var opcionesFicheroExportacion = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
        };
        if (!OperatingSystem.IsWindows())
            opcionesFicheroExportacion.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using (var ficheroExportacion = new FileStream(rutaExportacion, opcionesFicheroExportacion))
        {
            creado = true;
            resultadoExportacion = await CaeManager.Infrastructure.Exportacion.ExportacionCompletaTenant.ExportarAsync(
                scopeExportacion.ServiceProvider.GetRequiredService<CaeManagerDbContext>(),
                scopeExportacion.ServiceProvider.GetRequiredService<IFileStorageService>(),
                tenantIdAExportar, solicitante, contrasenaExportacion, ficheroExportacion);
        }

        CaeManager.Infrastructure.Exportacion.ExportacionCompletaTenant.Informar(resultadoExportacion, rutaExportacion, Console.Out);
        CaeManager.Infrastructure.Exportacion.ExportacionCompletaTenant.InformarContrasena(contrasenaExportacion, Console.Out);
    }
    // Cualquier excepción: el zip a medias se borra y se sale con 1.
    catch (Exception ex)
    {
        if (creado && File.Exists(rutaExportacion)) File.Delete(rutaExportacion);
        Console.Error.WriteLine(CaeManager.Infrastructure.Exportacion.ExportacionCompletaTenant.MensajeDeInterrupcion(ex));
        Environment.ExitCode = 1;
    }

    return;
}

// Detrás de un proxy inverso (Caddy, ver deploy/local/Caddyfile y Project-Hydra-Negocio/tecnico/DEPLOY.md),
// Kestrel solo ve tráfico HTTP interno; sin esto,
// UseHttpsRedirection/UseHsts no reconocen la petición original como HTTPS
// y pueden entrar en bucle de redirección.
//
// La configuración vive en CabecerasDeProxyDeBorde, no aquí: acepta las
// cabeceras de CUALQUIER origen (KnownProxies/KnownIPNetworks vacíos), así que
// la autenticidad de la IP del cliente depende enteramente de que Caddy
// descarte el X-Forwarded-For entrante y de que sea el único camino hasta el
// 8080. Ese es un supuesto de seguridad, y está escrito, medido y vigilado por
// trinquete en esa clase (REC-019) en vez de quedar aquí como un comentario.
// Antes de UseForwardedHeaders, que reescribe el par y consume la cabecera: el
// registro de inicios de sesión necesita los originales para creer
// X-Forwarded-For solo cuando el par es un proxy de confianza configurado
// (Seguridad:InicioSesion:ProxiesDeConfianza, ver IpClienteDeConfianza).
app.Use((contexto, siguiente) =>
{
    var xff = contexto.Request.Headers["X-Forwarded-For"].ToString();
    contexto.Features.Set(new CaeManager.Infrastructure.Seguridad.OrigenConexionCapturado(
        contexto.Connection.RemoteIpAddress, string.IsNullOrWhiteSpace(xff) ? null : xff));
    return siguiente(contexto);
});
app.UseForwardedHeaders(CabecerasDeProxyDeBorde.Opciones());

using (var scope = app.Services.CreateScope())
{
    // Migraciones__AlArrancar=false en staging y producción desde REC-017/P39
    // (docker-compose.*.yml, servicio "migrador"): el pre-deploy de arriba
    // (--preparar-arranque) ya es quien aplica el esquema en esos dos entornos, así
    // que este bloque no vuelve a tocarlo ahí. El valor por defecto (true)
    // sigue en pie para cualquier entorno que NO declare la variable — el
    // desarrollo local (docker-compose.yml, solo Postgres, sin contenedor
    // "app") y el arnés E2E (WebAppFixture) siguen migrando aquí, en el mismo
    // proceso que arranca. Con las dos vías activas a la vez no hay riesgo de
    // una sola réplica (las migraciones ya aplicadas no se repiten), pero si
    // se escalase a varias réplicas simultáneas volvería la carrera que
    // migrate-only existe para evitar — de ahí el apagador explícito en vez
    // de dejarlo siempre encendido.
    if (prepararArranque || app.Configuration.GetValue("Migraciones:AlArrancar", defaultValue: true))
    {
        await MigrarBaseDeDatosAsync(app.Configuration, scope.ServiceProvider);
    }

    var dbContext = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();

    var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
    var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
    var userStore = scope.ServiceProvider.GetRequiredService<IUserStore<ApplicationUser>>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();

    // Si alguien declaró la conexión de runtime, que la demuestre. La cadena
    // configurada solo prueba que existe una cadena: apuntarla al rol
    // propietario deja RLS igual de decorativa que no configurarla, y en
    // silencio. Se comprueba después de migrar, porque la propiedad se observa
    // sobre las tablas con RLS ya creadas, y sobre la conexión del contexto
    // inyectado, que es la que usará el tráfico.
    //
    // Y si NO está declarada, aquí solo se llega habiendo pasado por la puerta
    // de ResolverCadenaDeTrafico: o esto es Development, o alguien puso
    // Rls:PermitirIdentidadAdministrativaInsegura en un entorno que no es
    // Production (en Production esa clave impide arrancar). En los dos casos el tráfico
    // corre con el rol propietario, al que PostgreSQL no somete a RLS, y eso
    // tiene que decirse en CADA arranque y no solo en un comentario que nadie
    // vuelve a mirar — es lo que aportaba VerificacionRolRuntimeHostedService
    // (Módulo 8), retirado al fusionar porque comprobaba lo mismo que la línea
    // de arriba y su aviso quedaba inalcanzable detrás de ella.
    if (!string.IsNullOrWhiteSpace(app.Configuration.GetConnectionString("CaeManagerDbRuntime")))
    {
        await CaeManager.Infrastructure.Persistence.VerificacionIdentidadDeRuntime
            .ExigirIdentidadSometidaARlsAsync(dbContext);
    }
    else
    {
        logger.LogWarning(
            "[AVISO] Sin ConnectionStrings:CaeManagerDbRuntime, el tráfico conecta con el rol propietario " +
            "de las tablas, exento de RLS (superusuario o BYPASSRLS, y si no lo es, solo lo ata FORCE). El " +
            "aislamiento por tenant descansa hoy solo en el filtro global de EF Core, que no cubre SQL " +
            "crudo, IgnoreQueryFilters ni las tablas de Identity. Entorno: {Entorno}. Ver " +
            "deploy/bootstrap/roles-de-cluster.sql para aprovisionar cae_app_runtime.",
            app.Environment.EnvironmentName);
    }

    // Siembra:AlArrancar=false en "app" de staging y producción desde P0-2: allí
    // siembra el servicio "migrador" con --preparar-arranque (ver el modo, más
    // arriba), que es el único contenedor con la credencial del rol propietario
    // que piden FabricaContextoDeBootstrap y sus seeders administrativos. Sin ese apagador,
    // "app" intentaría crear el contexto de bootstrap sin CaeManagerDb y el
    // arranque moriría. Por defecto (true) siembra aquí, como siempre: el
    // desarrollo local y el arnés E2E no declaran la variable.
    if (prepararArranque || app.Configuration.GetValue("Siembra:AlArrancar", defaultValue: true))
    {
        // La matriz de escenarios de la demo a dirección se rechaza en Producción ANTES de
        // cualquier siembra: con el flag activo allí, el resto de seeders de demo habrían
        // escrito ya cuando la suya lanzara. Inerte sin DatosPrueba:EscenariosDireccion.
        EscenariosDireccionDemoSeeder.RechazarEnProduccion(app.Configuration, app.Environment);
        GestorCaeCarteraMultiTenantSeeder.RechazarEnProduccion(app.Configuration, app.Environment);
        Fichas360DemoSeeder.RechazarEnProduccion(app.Configuration, app.Environment);
        PilotoOutboundSeeder.RechazarEnProduccion(app.Configuration, app.Environment);
        CoberturaPantallasSeeder.RechazarFueraDeDevelopment(app.Configuration, app.Environment);
        AgenteExtensionDemoSeeder.RechazarFueraDeDevelopment(app.Configuration, app.Environment);
        InboundDemoSeeder.RechazarFueraDeDevelopment(app.Configuration, app.Environment);
        InboundVolumenSeeder.RechazarFueraDeDevelopment(app.Configuration, app.Environment);

        // Identidad ADMINISTRATIVA para los seeders que no son trafico de
        // aplicacion: IdentitySeeder escribe estado de sistema sin identidad de
        // usuario; el backfill de asignaciones y la instalación de plantillas estáticas
        // recorren los Tenants propietarios existentes, sin una sesión de usuario.
        // No se ejecutan bajo un rol sometido a RLS por-tenant
        // — ver FabricaContextoDeBootstrap, que explica los dos fallos concretos.
        // Los demas seeders siguen con el contexto inyectado a proposito: operan
        // dentro de un AmbitoTenantExplicito, que es lo que las politicas piden.
        await using var dbContextBootstrap = scope.ServiceProvider
            .GetRequiredService<CaeManager.Infrastructure.Persistence.FabricaContextoDeBootstrap>()
            .Crear();

        // Siembras de arranque: sin recálculo en línea del estado materializado; cada Tenant tocado va entero a la
        // cola (diseño del estado materializado, § 4.3 y § 7.3).
        using var sinRecalculoEstado = CaeManager.Application.EstadoMaterializado.AmbitoSinRecalculoEstado.Abrir(
            CaeManager.Application.EstadoMaterializado.AmbitoSinRecalculoEstado.MotivoSiembraDeArranque);

        // Sin sesión de usuario en el arranque no hay tenant que resolver por
        // claim — la siembra del Administrador inicial se ejecuta explícitamente
        // como tenant #1 (ver AmbitoTenantExplicito, Project-Hydra-Negocio/tecnico/docs/MULTITENANCY.md § 8.4).
        using (AmbitoTenantExplicito.Establecer(TenantSeedData.IdPorDefecto))
        {
            await IdentitySeeder.SeedAsync(userManager, roleManager, userStore, logger, app.Configuration, app.Environment, dbContextBootstrap);
        }

        // Los datos de prueba de CAE ya no se siembran en el tenant #1: en el
        // escenario de demo de Project-Hydra-Negocio/tecnico/ADR-004-delegacion-consultoras-cae.md, el tenant
        // #1 juega el papel de Consultora (sin datos operativos propios, § 5.1)
        // — DelegacionDemoSeeder los siembra en un tenant Cliente Delegante
        // nuevo y establece su propio AmbitoTenantExplicito internamente.
        await DelegacionDemoSeeder.SeedAsync(
            dbContext, userManager, userStore, app.Configuration, app.Environment, logger,
            almacen: scope.ServiceProvider.GetRequiredService<CaeManager.Application.Common.IFileStorageService>());

        // Matriz de estados de la demo a dirección — inerte salvo que
        // DatosPrueba:EscenariosDireccion esté activo además de DatosPrueba:Activo,
        // y lanza en Producción (ver EscenariosDireccionDemoSeeder).
        await EscenariosDireccionDemoSeeder.SeedAsync(dbContext, userManager, app.Configuration, app.Environment, logger);

        // Datos de ejemplo de la maqueta de las páginas 360, encima de la rama de Pizza Planet
        // de la matriz anterior — inerte salvo DatosPrueba:Fichas360, que exige además
        // DatosPrueba:EscenariosDireccion, y lanza en Producción (ver Fichas360DemoSeeder).
        await Fichas360DemoSeeder.SeedAsync(dbContext, app.Configuration, app.Environment, logger);

        // Operador CAE externo con un Gestor CAE en cartera sobre dos Tenants
        // beneficiarios y un tercero fuera de ella, solo para su colección E2E —
        // inerte salvo DatosPrueba:GestorCaeCarteraMultiTenant, y lanza en Producción.
        await GestorCaeCarteraMultiTenantSeeder.SeedAsync(dbContext, userManager, app.Configuration, app.Environment, logger);

        // Datos de la demostración local del agente de la extensión, encima de la rama anterior: inerte salvo
        // DatosPrueba:AgenteExtension, y lanza fuera de Development.
        await AgenteExtensionDemoSeeder.SeedAsync(dbContext,
            scope.ServiceProvider.GetRequiredService<CaeManager.Application.Common.IFileStorageService>(),
            app.Configuration, app.Environment, logger);

        // Siembra del piloto del Servicio TALVEG Outbound: un Operador CAE externo de demostración
        // y seis Tenants propietarios con un estado objetivo declarado — inerte salvo
        // DatosPrueba:PilotoOutbound:Activo (con DatosPrueba:Activo), y lanza en Producción.
        var siembraPilotoOutbound = await PilotoOutboundSeeder.SeedAsync(
            dbContext, userManager, userStore,
            scope.ServiceProvider.GetRequiredService<CaeManager.Application.Common.IFileStorageService>(),
            app.Configuration, app.Environment, logger);

        // Siembra de cobertura para la revisión visual 1:1: un ejemplar de cada estado de pantalla en dos
        // Tenants propietarios nuevos — inerte salvo DatosPrueba:Cobertura:Activo (con DatosPrueba:Activo),
        // y lanza fuera de Development (ver CoberturaPantallasSeeder).
        await CoberturaPantallasSeeder.SeedAsync(dbContext, userManager, app.Configuration, app.Environment, logger);

        // Siembra de la línea Inbound para la revisión de sus pantallas: un Tenant TCE con contratos de acceso en cada
        // estado y plantillas de requisitos, y tres Tenants TEC con su Usuario único — inerte salvo
        // DatosPrueba:Inbound:Activo (con DatosPrueba:Activo), y lanza fuera de Development (ver InboundDemoSeeder).
        await InboundDemoSeeder.SeedAsync(
            dbContext, userManager, userStore,
            scope.ServiceProvider.GetRequiredService<CaeManager.Application.Common.IFileStorageService>(),
            app.Configuration, app.Environment, logger);

        // Su línea Inbound del Producto Contratado, la única fila de esa siembra con el rol propietario: en
        // ProductosContratados solo inserta cae_app_aprovisionamiento bajo Sesión Privilegiada (DECISION_LOG 2026-11-16;
        // ver LineaInboundDemoSeeder y FronteraDeSeedersDeBootstrapTests). Mismas claves y misma guarda de Development.
        await LineaInboundDemoSeeder.SeedAsync(dbContextBootstrap, app.Configuration, app.Environment, logger);

        // El marcador de Tenant TEC participante (D3) de sus tres Tenants TEC, con el mismo rol y por la misma razón: el
        // trigger proteger_es_participante_tec solo deja ponerlo a cae_app_aprovisionamiento o a un superusuario (ver
        // ParticipanteTecDemoSeeder y FronteraDeSeedersDeBootstrapTests). Mismas claves y misma guarda de Development.
        await ParticipanteTecDemoSeeder.SeedAsync(dbContextBootstrap, app.Configuration, app.Environment, logger);

        // Siembra de volumen de Inbound (V10, línea base de B-15): un Tenant TCE con 300 Centros, siete Tenants TEC aportantes y
        // unos mil documentos pendientes de validar, para medir la cola de validación y el evaluador de aptitud — inerte salvo
        // DatosPrueba:InboundVolumen:Activo (con DatosPrueba:Activo), y lanza fuera de Development (ver InboundVolumenSeeder).
        // Con el contexto de tráfico y el almacén de documentos: los documentos de los Tenants TEC llevan su archivo de prueba.
        var volumenInbound = await InboundVolumenSeeder.SeedAsync(
            dbContext, userManager, userStore,
            scope.ServiceProvider.GetRequiredService<CaeManager.Application.Common.IFileStorageService>(),
            app.Configuration, app.Environment, logger);

        // Su línea Inbound del Producto Contratado, con el rol propietario y por la misma razón que la de la siembra Inbound:
        // sin ella la Gestora CAE del Tenant TCE de volumen no abre la cola (gate DN-7). DECISION_LOG 2026-12-05, opción (a):
        // solo en Development, con el marcador de demo y las dos claves de la siembra de volumen; después de ella, que crea el
        // Tenant (ver LineaInboundDemoSeeder y FronteraDeSeedersDeBootstrapTests).
        await LineaInboundDemoSeeder.SeedVolumenAsync(dbContextBootstrap, app.Configuration, app.Environment, logger);

        // El marcador de participante y el CIF del Tenant propietario de los siete TEC, también en bases ya sembradas.
        await ParticipanteTecDemoSeeder.SeedVolumenAsync(dbContextBootstrap, app.Configuration, app.Environment, logger);

        // Las asignaciones de Trabajadores que sembraron las dos siembras Inbound nacen pendientes de confirmar, y cae_app_runtime
        // no puede confirmarlas (es el Tenant TCE quien decide): se confirman con el rol propietario, solo las de la siembra, solo
        // en Development y con la clave de una de las dos (ver ConfirmacionAsignacionesDemoSeeder y FronteraDeSeedersDeBootstrapTests).
        await ConfirmacionAsignacionesDemoSeeder.SeedAsync(dbContextBootstrap, app.Configuration, app.Environment, logger);

        // Las evidencias de volumen, ya con la línea contratada y las asignaciones confirmadas: la base solo acepta las de un
        // original que el contrato deja leer. Después revoca el consentimiento del Tenant TEC que el perfil da por revocado.
        await InboundVolumenSeeder.SeedEvidenciasAsync(dbContext, volumenInbound, logger);

        // El control de acceso físico de la siembra Inbound, para el recorrido E2E (AF-09): la portería, las evidencias y la
        // credencial del primer Trabajador de Montajes Moncayo — inerte salvo DatosPrueba:Inbound:AccesoFisico (con la
        // siembra Inbound), y lanza fuera de Development (ver AccesoFisicoDemoSeeder). Después de la confirmación: copia los
        // documentos que el Tenant TCE lee, y solo lee los de un Trabajador con su asignación Confirmada (C4).
        await AccesoFisicoDemoSeeder.SeedAsync(dbContext, userManager,
            scope.ServiceProvider.GetRequiredService<CaeManager.Application.Common.IFileStorageService>(),
            app.Configuration, app.Environment, logger);

        // Su línea Outbound de gestión propia (P), con el mismo rol y la misma razón: los Tenants de demostración que gestionan
        // su CAE con su propio personal (hoy el Tenant Beta de la cobertura) la llevan y ningún otro. Sin backfill en
        // producción: un Tenant sin el marcador de TEC participante y sin P es «Outbound heredado». Después de la cobertura, que crea ese Tenant; inerte fuera de
        // Development (ver LineaOutboundGestionPropiaDemoSeeder).
        await LineaOutboundGestionPropiaDemoSeeder.SeedAsync(dbContextBootstrap, app.Configuration, app.Environment, logger);

        // Segundo tenant, exclusivamente para verificación E2E multi-tenant con
        // navegador real (ver Project-Hydra-Negocio/tecnico/PLAN-MIGRACION-MULTITENANT.md § 6) — inerte salvo
        // que SegundoTenant:Activo esté configurado explícitamente.
        await SegundoTenantSeeder.SeedAsync(dbContext, userManager, userStore, app.Configuration, app.Environment, logger);

        // Despues de TODOS los sembradores, no dentro de ninguno: la verificacion
        // IA se reconcilia sobre los tenants de demo que ya existen, no solo sobre
        // los que se acaban de crear. Colgarla de un camino de siembra dejo cinco
        // de seis tenants sin encender en produccion (ver el metodo).
        await DatosPruebaSeeder.ReconciliarVerificacionIaEnTenantsDeDemoAsync(
            dbContext, app.Configuration, logger);

        // Nivel 0 (DEC-33, REC-035): sin esto, el Nivel 1 que la reconciliación
        // de arriba acaba de encender no basta — la instrucción documentada de
        // tratamiento IA es el gate que se comprueba primero, y sin ella ningún
        // tenant de demo llega a ejercitar IA de verdad. Deliberadamente solo el
        // tenant #1 (ver el método): el segundo tenant y el Cliente Delegante de
        // demo quedan sin instrucción, como control negativo vivo.
        await DatosPruebaSeeder.SembrarInstruccionTratamientoIaTenantPrincipalAsync(
            dbContext, app.Configuration, logger);

        // Al final a propósito: aprovisiona la delegación de soporte —apagada—
        // de todo tenant que exista, incluidos los que acaben de sembrarse.
        // Idempotente, así que cubre también los tenants creados en arranques
        // anteriores. Aprovisionar no concede acceso: abrirlo exige motivo y
        // ventana (ver DelegacionesSoporteSeeder).
        await DelegacionesSoporteSeeder.SeedAsync(dbContext, app.Configuration, logger);

        // Después de todo lo anterior: traslada el reparto de responsabilidad
        // operativa (delegaciones comerciales) a las tablas de asignación,
        // incluyendo los tenants que se acaben de sembrar. Ya no deriva carteras
        // de Empresa.EjecutivoUsuarioId (D-7: la referencia no concede alcance). Es
        // idempotente y reconciliador, así que se ejecuta en cada arranque hasta
        // que la doble escritura quede establecida (F1 del plan de migración).
        await AsignacionesOperativasBackfillSeeder.SeedAsync(dbContextBootstrap, logger);
        await PlantillasRespuestaSeeder.SeedAsync(dbContextBootstrap);
        await CaeManager.Infrastructure.EstadoMaterializado.EncoladoTrasAmbitoSinRecalculo.CerrarYEncolarAsync(
            sinRecalculoEstado, app.Services.GetRequiredService<IServiceScopeFactory>(), logger);

        // Autoverificación del piloto, después de TODA la siembra: mide con las consultas de las
        // pantallas y compara con la matriz. Si esta ejecución sembró, una discrepancia —o no poder
        // medir— tumba el arranque con el contador y el Tenant; en un re-arranque solo avisa, pase lo
        // que pase en la medición, porque tras un ensayo los datos cambian a propósito. Un Tenant con
        // datos de otra versión de la siembra, en el que no se escribe, no se mide cuando esta
        // ejecución sembró los demás: se avisa con su nombre, y ni él ni lo del lote entero tumban el
        // arranque. Qué Tenants son lo dice la lista que la siembra calculó antes de escribir, no una
        // lectura posterior. La decisión vive en PilotoOutboundAutoverificacion.MedirYExigirOAvisarAsync;
        // aquí solo se invoca.
        if (siembraPilotoOutbound is not null)
            await PilotoOutboundAutoverificacion.MedirYExigirOAvisarAsync(
                app.Services.GetRequiredService<IServiceScopeFactory>(),
                OpcionesPilotoOutbound.Leer(app.Configuration), siembraPilotoOutbound.Escribio,
                siembraPilotoOutbound.TenantsConDatosDeOtraVersion, logger);
    }
}

// --preparar-arranque termina aquí: esquema migrado y siembra hecha, sin Kestrel.
// Liberar el host vacía el logger de Serilog (y su lote hacia Seq) antes de
// salir, igual que en --migrate-only.
if (prepararArranque)
{
    await app.DisposeAsync();
    return;
}

// Registrado antes del manejo de excepciones para envolverlo por completo:
// una petición que termina en 500 vía UseExceptionHandler se sigue
// registrando aquí con su código de estado final, no como si hubiera ido bien.
//
// EnrichDiagnosticContext corre al cerrar la petición, cuando el tenant ya
// está resuelto — por eso los servicios se piden a ctx.RequestServices y no
// por constructor: ITenantActual es scoped y este callback lo comparte un
// middleware singleton. Es lo que hace que la traza HTTP (descargas de
// documentos, exports, endpoints de identidad) salga correlacionada con el
// tenant igual que la de MediatR, que se correlaciona en LoggingBehavior.
app.UseSerilogRequestLogging(opciones =>
{
    opciones.EnrichDiagnosticContext = (contextoDiagnostico, contextoHttp) =>
    {
        var tenantActual = contextoHttp.RequestServices.GetService<ITenantActual>();
        if (tenantActual?.TenantId is { } tenantId)
            contextoDiagnostico.Set("TenantId", tenantId);

        var usuarioId = contextoHttp.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (!string.IsNullOrEmpty(usuarioId))
            contextoDiagnostico.Set("UsuarioId", usuarioId);
    };
});

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();

// Antes de todo lo que produce respuesta (páginas, endpoints y estáticos):
// las cabeceras han de ir en cualquier respuesta, incluidas las de error.
app.UseCabecerasSeguridad();

// Antes de todo lo que consulta la base, para que la cabecera recoja también el coste de los
// middlewares. Solo registra un OnStarting: decide en ese momento (usuario ya autenticado, tipo
// de respuesta ya fijado) si la añade. Apagado salvo Observabilidad:ServerTiming:Habilitado.
app.UseServerTimingCosteCarga();

// Detrás de las cabeceras de seguridad (el 503 las reaplica y conserva el HSTS; ver
// PresupuestoMemoriaAgotadoExtensions): sin hueco en el presupuesto de memoria de
// documentos se responde 503 con Retry-After, no 500.
app.UsePresupuestoMemoriaAgotadoComo503();

// Opciones registradas arriba (Configure<RequestLocalizationOptions>).
app.UseRequestLocalization();

// Tras el enrutado implícito y antes de autenticar: el preflight OPTIONS del
// formulario de demo de talveg.es se contesta aquí. Sin política por defecto,
// así que solo actúa en los endpoints con RequireCors (hoy, solo ese).
app.UseCors();

app.UseAuthentication();

// Tras UseAuthentication (el límite de /cuenta distingue anónimo/autenticado; el de
// /api/v1 reparte por clave presentada o IP, sin esperar a ApiKey) y ANTES de
// UseContextoExtension y de todo lo que consulta la base: ese es el trabajo que el
// límite protege, y por eso el cupo de la entrega a la extensión se gasta antes del
// esquema de extensión, también en una petición que acabe en 401 o 403.
app.UseRateLimiter();

// Solo en /extension/* y con el token de extensión: fija la identidad de ese esquema y
// resuelve el Tenant solicitado antes del rol efectivo y de cualquier consulta de
// negocio. La cookie no entra en esa petición (ver ContextoExtensionMiddleware).
app.UseContextoExtension();

// Inmediatamente después de UseAuthentication y ANTES de UseAuthorization: una
// sesión privilegiada de plataforma no lleva rol de negocio, y las puertas
// [Authorize(Roles = …)] preguntan al principal, no a CurrentUserService (ver
// SesionPrivilegiadaSinRolDeNegocioMiddleware).
app.UseSesionPrivilegiadaSinRolDeNegocio();

// Inmediatamente después del anterior y ANTES de UseAuthorization: bajo un
// workspace delegado (plano 2) el claim de rol es el del tenant de ORIGEN, y
// las puertas [Authorize(Roles = …)] lo creerían. Aquí se sustituye por el rol
// efectivo de la cartera de ese workspace (ver RolEfectivoDelWorkspaceMiddleware).
// Inmediatamente ANTES de UseRolEfectivoDelWorkspace: sin selección, si la
// cartera del Gestor CAE tiene un único Tenant beneficiario externo y su Tenant
// de origen no está gestionado, emite la cookie de ese Tenant y redirige a la
// misma página, que ya llega con la selección y pasa por la sustitución de rol
// y la revalidación como cualquier otra (ver TenantBeneficiarioPorDefectoMiddleware).
app.UseTenantBeneficiarioPorDefecto();

app.UseRolEfectivoDelWorkspace();

// Una cuenta a medio activar (contraseña temporal sin cambiar, o Administrador
// sin 2FA) no alcanza nada fuera de /cuenta/. Antes esas dos obligaciones solo
// las imponía MainLayout, que es una pantalla: con la cookie ya emitida se
// llegaba a cualquier endpoint autenticado sin renderizar ningún layout — entre
// ellos la descarga de PDFs (ver CuentaAMedioActivarSinAccesoMiddleware).
app.UseCuentaAMedioActivarSinAcceso();

app.UseAuthorization();

// Antes de UseAntiforgery: la reejecución de /not-found tras un 400 de antiforgery reentra aquí con el
// rechazo de la primera pasada y, sin esto, el framework lanza y la respuesta acaba en 500 (ver
// RechazoDeAntiforgeryReejecutadoMiddleware).
app.UseRechazoDeAntiforgeryReejecutado();
app.UseAntiforgery();

// Después de UseAuthentication (hace falta el usuario resuelto) y antes de
// los endpoints y componentes. No antes de que nada resuelva el tenant:
// UseRolEfectivoDelWorkspace ya lo hizo más arriba, y entre los dos median
// UseCuentaAMedioActivarSinAcceso, UseAuthorization y UseAntiforgery, que pueden cortar la petición sin pasar por aquí (REC-189,
// ver el porqué y por qué no es un agujero de autorización en el doc-comment
// de UseRevalidacionClienteActivo).
app.UseRevalidacionClienteActivo();

// D-11: /salud añade la revisión desplegada en una cabecera, sin tocar su cuerpo ni su código.
app.UseRevisionEnSalud(Environment.GetEnvironmentVariable(CaeManager.Web.Services.RevisionDesplegada.Variable));

// Los archivos estáticos (JS/CSS) no son sensibles y nunca deben exigir
// sesión iniciada — dejarlos detrás de la FallbackPolicy generaba una
// carrera real: en una navegación fresca, blazor.web.js y nuestros propios
// módulos JS a veces se pedían antes de que la cookie de auth completara su
// ida y vuelta, y un import() dinámico fallido no se reintenta solo.
app.MapStaticAssets().AllowAnonymous();
app.MapHealthChecks("/salud").AllowAnonymous();
// Los endpoints con sesión del Núcleo y de Facturación van en este grupo (decisión O-1 (b)): con papel Inbound nacen
// cerrados, salvo los que llevan .AbiertoConPapelInbound(). Prefijo vacío: el grupo solo añade el metadato, no cambia
// ninguna ruta. Los de Outbound se cierran ruta a ruta con .DeOutbound(); los anónimos (webhooks, token de la API v1)
// y la API v1 quedan fuera, sin sesión ni papel. NucleoPorPapelInboundTests exige que no quede ninguno fuera.
var nucleoYFacturacion = app.MapGroup(string.Empty).DelNucleoOFacturacion();
nucleoYFacturacion.MapIdentityEndpoints();
nucleoYFacturacion.MapIdiomaEndpoints();
app.MapClientesEndpoints();
nucleoYFacturacion.MapAsignacionesEndpoints();
nucleoYFacturacion.MapEmpresasEndpoints();
nucleoYFacturacion.MapCentrosEndpoints();
app.MapIncidenciasEndpoints();
nucleoYFacturacion.MapFacturacionEndpoints();
nucleoYFacturacion.MapDocumentosEndpoints();
app.MapImportacionEndpoints();
nucleoYFacturacion.MapTrabajadoresEndpoints();
nucleoYFacturacion.MapFirmasGuardadasEndpoints();
nucleoYFacturacion.MapLogoTenantEndpoints();
nucleoYFacturacion.MapRequisitosDocumentalesEndpoints();
app.MapComunicacionesEndpoints();
app.MapSubcontratasEndpoints();
app.MapVisitasEndpoints();
nucleoYFacturacion.MapVehiculosEndpoints();
app.MapProyectosEndpoints();
app.MapGestionesEndpoints();
app.MapCuadroDireccionEndpoints();
app.MapReportesEndpoints();
nucleoYFacturacion.MapAuditoriaEndpoints();
nucleoYFacturacion.MapClienteActivoEndpoints();
// Entrada por sesión privilegiada (plano 3, B1). Aparte del anterior a
// propósito: aquél acumula ramas de autorización en un OR y éste no debe
// añadirse a ese OR — ver SesionSoporteEndpoints.
nucleoYFacturacion.MapSesionSoporteEndpoints();
app.MapExtensionTokenEndpoints();
app.MapAcreditacionesPendientesEndpoints();
app.MapTenantsBeneficiariosExtensionEndpoints();
app.MapMarcarAcreditacionSubidaEndpoints();
app.MapEntregaArchivoExtensionEndpoints();
// El agente de la extensión, demostración local: 404 salvo con AgenteExtension:Activo en Development.
app.MapAgenteExtensionEndpoints();
// Inbound (demo P6): el archivo de un Documento del Tenant TEC desde la validación del Gestor CAE del Tenant TCE. Fuera del
// grupo del Núcleo a propósito: es de Inbound y lo decide ObtenerArchivoParaValidarInboundQuery (ValidarInbound, cartera y
// autorización de lectura del Tenant TEC).
app.MapArchivoValidacionInboundEndpoints();
// La copia del certificado de aptitud que guarda el Tenant TCE; la decide y la registra ObtenerCopiaCertificadoAptitudQuery.
app.MapCopiaCertificadoAptitudEndpoints();
// B-29 PR 4: el PDF de la Información del Centro para el visor del Tenant TEC; lo decide DescargarInformacionCentroTecQuery.
app.MapInformacionCentroTecEndpoints();
// La descarga de la bitácora de ingresos (AF-08) tampoco es del Núcleo: la decide ObtenerBitacoraIngresosQuery (LeerInbound y cartera).
app.MapBitacoraIngresosEndpoints();
// La importación masiva de Empresas contratistas (IN-34) comprueba papel, operación, GestionarInbound y autoridad de carga
// masiva antes de analizar el XLSX. El pipeline y el comando repiten esas comprobaciones. El alta mínima comprueba el
// alcance de Empresas contratistas por fila.
app.MapImportacionEmpresasContratistasEndpoints();
nucleoYFacturacion.MapVistaVocabularioPreviewEndpoints();
nucleoYFacturacion.MapVistaDemoEndpoints();
nucleoYFacturacion.MapConectarMicrosoft365Endpoints();
app.MapWebhookMicrosoft365Endpoints();
app.MapWebhookWhatsAppEndpoints();
app.MapWebhookStripeEndpoints();
app.MapSolicitudDemoEndpoints();

// API pública v1 (P3-29) — solo lectura, no publicada todavía. Un único
// grupo con la política de auth/rate-limit aplicada una vez, en vez de por
// endpoint: ningún MapXxxApiEndpoints necesita saber que existen.
//
// P41c: quien llama con una ClaveApi es una integración externa, no una persona,
// y el handler de la clave mete el Id de la clave como NameIdentifier, así que
// sin este filtro cualquier escritura futura de este grupo se auditaría como
// `Persona`. Hoy el grupo solo mapea GET, y lo único que escribe dentro del grupo
// es el contador de `UsosApiDiarios` (RastroUsoApiEndpointFilter), que no pasa por
// la auditoría, de modo que el filtro no corrige ninguna fila: cierra la puerta a
// la primera que llegue. `ClaveApi.RegistrarUso` se escribe antes, en el handler
// de autenticación, con su propio ámbito de actor.
var apiV1 = app.MapGroup("/api/v1")
    .RequireAuthorization("ApiPublica")
    .RequireRateLimiting("ApiPublica")
    .AddEndpointFilter<ActorIntegracionExternaEndpointFilter>()
    .AddEndpointFilter<AlcanceIntegracionEndpointFilter>()
    .AddEndpointFilter<RastroUsoApiEndpointFilter>();
apiV1.MapRecursosApiV1();

// Fuera del grupo: quien pide el token aún no lo tiene.
app.MapTokenIntegracionEndpoint();

// El documento OpenAPI describe una API sin anunciar (OWASP API9:2023): exige
// clave mientras no se decida publicarlo. Solo el entorno del escaneo ZAP de CI
// lo abre, y por entorno: una variable suelta podría reabrirlo en producción.
// Con clave deja rastro como el resto de la API v1; el escaneo anónimo no tiene
// clave a la que atribuirlo.
var documentoOpenApi = app.MapOpenApi("/api/v1/openapi.json");
if (app.Environment.IsEnvironment("Escaneo"))
    documentoOpenApi.AllowAnonymous();
else
    documentoOpenApi.RequireAuthorization("ApiPublica").AddEndpointFilter<IEndpointConventionBuilder, RastroUsoApiEndpointFilter>();

// /_blazor solo con WebSocket, para que LimitadorConexionesBlazor cuente conexiones vivas
// (ver TransporteBlazor).
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .Finally(CaeManager.Web.Services.TransporteBlazor.SoloWebSocket);

app.Run();

// Las migraciones (DDL: CreateTable, y desde HabilitarRlsPostgres además
// ENABLE ROW LEVEL SECURITY / CREATE POLICY) exigen el rol propietario de
// las tablas — el rol de runtime que Project-Hydra-Negocio/tecnico/RUNBOOK-RLS.md provisiona para
// ConnectionStrings:CaeManagerDbRuntime no tiene privilegios de DDL a
// propósito (es justo lo que hace que RLS lo restrinja de verdad). Por eso
// las migraciones se aplican con una instancia propia apuntando siempre a
// CaeManagerDb (el rol propietario), sin pasar por el DbContext inyectado —
// que desde que se configura CaeManagerDbRuntime usa ese rol restringido
// para todo lo demás (ver TenantRlsConnectionInterceptor). Donde
// CaeManagerDbRuntime no está configurado (el desarrollo local con dotnet run;
// staging, producción y el arnés E2E sí lo configuran) el tráfico cae a
// CaeManagerDb, pero solo EF al migrar limita cada espera de cerrojo a 2 s.
static async Task MigrarBaseDeDatosAsync(IConfiguration configuration, IServiceProvider servicios)
{
    var cadenaMigraciones = configuration.GetConnectionString("CaeManagerDb")
        ?? throw new InvalidOperationException("Falta ConnectionStrings:CaeManagerDb para migrar.");
    await using var dbContextMigraciones = new CaeManagerDbContext(
        CaeManager.Infrastructure.Persistence.Migraciones.ConexionMigracionesEf.CrearOpciones(cadenaMigraciones),
        servicios.GetRequiredService<IDataProtectionProvider>(),
        new TenantActualAmbiental());

    // P1-M3: una base con las 185 migraciones anteriores a la compactación pasa
    // a la línea base solo reescribiendo su historial (el esquema ya es el
    // mismo); una base nueva la aplica EF. Cualquier historial que no sea uno
    // de esos dos (o el ya transicionado) aborta aquí sin tocar nada.
    //
    // El migrador (--migrate-only, --preparar-arranque) sale sin arrancar el
    // host, así que nada inicializa ni vacía el hub de Sentry por su cuenta: se
    // resuelve aquí (la resolución lo inicializa) y se vacía tras avisar, para
    // que el aviso llegue antes de que el proceso termine.
    var loggerMigraciones = servicios.GetRequiredService<ILoggerFactory>().CreateLogger("CaeManager.Migraciones");
    var hubSentry = servicios.GetService<Sentry.IHub>();
    var alerta = servicios.GetRequiredService<IAlertaOperativa>();
    try
    {
        var transicion = await CaeManager.Infrastructure.Persistence.Migraciones.TransicionLineaBaseCompactada.AplicarAsync(
            cadenaMigraciones,
            Microsoft.EntityFrameworkCore.Infrastructure.ProductInfo.GetVersion(),
            CancellationToken.None);
        if (transicion == CaeManager.Infrastructure.Persistence.Migraciones.ResultadoTransicionLineaBase.Aplicada)
        {
            var mensaje = CaeManager.Infrastructure.Persistence.Migraciones.TransicionLineaBaseCompactada.MensajeAplicada;
            loggerMigraciones.LogWarning("{Mensaje}", mensaje);
            alerta.Emitir(mensaje, NivelAlertaOperativa.Aviso);
        }
    }
    catch (CaeManager.Infrastructure.Persistence.Migraciones.TransicionLineaBaseAbortadaException ex)
    {
        var esperadas = CaeManager.Infrastructure.Persistence.Migraciones.TransicionLineaBaseCompactada.IdsHistoriaPrevia.Count;
        loggerMigraciones.LogCritical(CaeManager.Infrastructure.Persistence.Migraciones.RegistroTransicionLineaBase.MensajeAbortada
            + " Se esperaban {Esperadas} migraciones previas, faltan {Faltan} y sobran {Sobran}."
            + " Faltan: [{IdsFaltan}]. Sobran: [{IdsSobran}]. {Diagnostico}",
            esperadas, ex.Faltan.Count, ex.Sobran.Count,
            string.Join(", ", ex.Faltan), string.Join(", ", ex.Sobran), DiagnosticoExcepcion.Describir(ex));
        alerta.Emitir(CaeManager.Infrastructure.Persistence.Migraciones.RegistroTransicionLineaBase.ComponerAlerta(ex), NivelAlertaOperativa.Critica);

        // El proceso termina con esta excepción sin pasar por la liberación del
        // host: se vacía aquí el logger de Serilog (UseSerilog, sin
        // preserveStaticLogger, también lo deja en Log.Logger) para que el aviso
        // crítico no se quede en el lote hacia Seq (hallazgo de Codex).
        await Serilog.Log.CloseAndFlushAsync();
        throw;
    }
    finally
    {
        if (hubSentry is not null)
            await hubSentry.FlushAsync(TimeSpan.FromSeconds(5));
    }

    await dbContextMigraciones.Database.MigrateAsync();

    // P6: la clave del contexto RLS firmado la registra quien tiene la
    // identidad propietaria, y en staging y producción ese es solo el
    // migrador. Cada ejecución registra una nueva: rota en cada despliegue, y
    // relanzar el migrador la renueva sin desplegar.
    await CaeManager.Infrastructure.Persistence.ContextoRls.ClaveContextoRls.RegistrarAsync(
        cadenaMigraciones,
        servicios.GetRequiredService<IDataProtectionProvider>(),
        CaeManager.Infrastructure.Persistence.ContextoRls.ClaveContextoRls.VigenciaPorDefecto,
        CancellationToken.None);
}

namespace CaeManager.Web.Services
{
    /// <summary>
    /// D-2: filtro de eventos de Sentry (el que Program.cs pasa al
    /// <c>SetBeforeSend</c> de <c>PrivacidadDeSentry.Configurar</c>, que lo
    /// aplica antes de dejar la URL en su origen) que acota la captura
    /// automática de peticiones HTTP fallidas de Sentry.AspNetCore (ver
    /// Program.cs, junto a <c>UseSentry</c>) para que un Seq caído no ahogue
    /// el resto de Sentry con un evento por cada exportación OTLP fallida.
    ///
    /// Acotado a propósito: solo mira la URL de destino, y solo actúa si
    /// coincide con la de ingesta de Seq — un 5xx real contra cualquier otro
    /// destino (Anthropic, Microsoft Graph, Stripe, WhatsApp...)
    /// sigue generando su evento normal, sin pasar por este filtro.
    ///
    /// No es un descarte total: dentro de la ventana de enfriamiento se deja
    /// pasar el primer fallo (visibilidad inmediata de que Seq cayó) y luego,
    /// como mucho uno cada <see cref="VentanaEnfriamiento"/> mientras se
    /// mantenga caído — una serie de eventos espaciados en Sentry, no un
    /// flood ni un silencio total. Estado en memoria de proceso (no
    /// persistido): un reinicio del proceso reinicia la ventana, lo cual es
    /// aceptable porque el propio reinicio ya es una señal visible en Sentry
    /// por otras vías (arranque, releases).
    ///
    /// Estado de instancia, no estático a propósito: un único
    /// <c>Program.cs</c> crea una sola instancia (cerrada en el lambda del
    /// filtro de eventos) para toda la vida del proceso, pero cada test
    /// puede construir la suya sin pisar el reloj de los demás.
    /// </summary>
    public sealed class CortacircuitoEventosSeqCaido(string urlSeq)
    {
        internal static readonly TimeSpan VentanaEnfriamiento = TimeSpan.FromMinutes(30);

        private long _ultimoPermitidoTicks = DateTime.MinValue.Ticks;

        public bool DebeDescartar(SentryEvent evento) => DebeDescartarEn(evento, DateTime.UtcNow);

        /// <summary>
        /// Pública solo para poder testear la ventana de enfriamiento con
        /// tiempos explícitos, sin esperas reales ni <c>InternalsVisibleTo</c>
        /// en <c>CaeManager.Web</c> (mismo patrón que otros métodos puros del
        /// proyecto, ver <c>WebhookWhatsAppEndpoints.EsFirmaValida</c>).
        /// </summary>
        public bool DebeDescartarEn(SentryEvent evento, DateTime ahora)
        {
            if (!EsDestinoSeq(evento.Request?.Url))
                return false; // No es Seq: nunca se toca — control positivo del resto de integraciones.

            var ahoraTicks = ahora.Ticks;
            var ultimo = Interlocked.Read(ref _ultimoPermitidoTicks);
            if (ahoraTicks - ultimo < VentanaEnfriamiento.Ticks)
                return true; // Dentro de la ventana: ya se avisó recientemente, descarta.

            // Fuera de ventana (o primera vez): esta llamada "gana" el turno de
            // avisar si consigue mover el reloj; si otra llamada concurrente ya
            // lo movió primero, esta se descarta en vez de duplicar el aviso.
            return Interlocked.CompareExchange(ref _ultimoPermitidoTicks, ahoraTicks, ultimo) != ultimo;
        }

        /// <summary>
        /// Comparación ESTRUCTURADA (esquema + host + puerto), no un
        /// <c>string.Contains</c> sobre la URL cruda — revisión adversaria:
        /// un <c>Contains</c> da falsos positivos (<c>https://seq.talveg.es.ejemplo.com/…</c>
        /// contendría la URL de Seq como substring) y falsos negativos por
        /// normalización (puerto explícito, escapes). <c>Uri.Compare</c> con
        /// <c>UriComponents.SchemeAndServer</c> evita ambos: compara "es el
        /// mismo servidor", no "el texto se parece".
        /// </summary>
        private bool EsDestinoSeq(string? url)
        {
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(urlSeq))
                return false;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uriEvento))
                return false;
            if (!Uri.TryCreate(urlSeq, UriKind.Absolute, out var uriSeq))
                return false;

            return Uri.Compare(
                uriEvento, uriSeq, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped,
                StringComparison.OrdinalIgnoreCase) == 0;
        }
    }

    /// <summary>
    /// D-3 (Sentry DOTNET-8): envuelve <c>CookieAuthenticationOptions.Events.OnValidatePrincipal</c>
    /// para que una ruta concreta (pensada para <c>/Error</c>) no dispare la
    /// revalidación del security stamp contra la base — sin ella,
    /// <c>SecurityStampValidator</c> (cableado por <c>AddIdentityCookies()</c>,
    /// ver Program.cs) puede agotar los 6 reintentos de
    /// <c>ConfiguracionDeContexto</c> con la base caída justo en la petición
    /// que debería informar del fallo.
    ///
    /// Comprobado en aislamiento contra el framework compartido real (no de
    /// memoria): en el momento en que <c>ConfigureApplicationCookie</c>
    /// ejecuta su delegado, <c>options.Events.OnValidatePrincipal</c> YA es
    /// <c>SecurityStampValidator.ValidatePrincipalAsync</c> — <c>Configure</c>
    /// aplica los delegados en el orden en que se registraron, y
    /// <c>AddIdentityCookies()</c> se registra antes. Este método conserva esa
    /// referencia y solo la salta para la ruta indicada; cualquier otra ruta
    /// sigue revalidando exactamente igual que hoy.
    ///
    /// Por qué es seguro saltárselo en <c>/Error</c>: cuando SÍ revalida con
    /// éxito, <c>SecurityStampValidator</c> puede volver a firmar al usuario
    /// con un <c>ClaimsPrincipal</c> fresco (roles y demás claims
    /// actualizados desde su última emisión) — es la garantía de que un
    /// cambio de rol o una contraseña cambiada se reflejan sin esperar a que
    /// expire la cookie. <c>Error.razor</c> no usa <c>HttpContext.User</c>
    /// para nada (ni roles, ni tenant, ni ninguna acción — solo el
    /// <c>TraceIdentifier</c> de la petición) y no tiene <c>[Authorize]</c>
    /// propio (lleva <c>[AllowAnonymous]</c>, la excepción explícita al
    /// <c>FallbackPolicy</c> que exige sesión en el resto del sitio), así que
    /// no hay ninguna decisión de autorización en esa página que dependa de
    /// una revalidación fresca. Comparación de ruta EXACTA (no por prefijo)
    /// para que el salto no se cuele a ninguna otra ruta que empiece igual.
    /// </summary>
    public static class OmitirRevalidacionDeStampEnRuta
    {
        public static void Configurar(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions options, string ruta)
        {
            var revalidarOriginal = options.Events.OnValidatePrincipal;
            var rutaExacta = new Microsoft.AspNetCore.Http.PathString(ruta);
            options.Events.OnValidatePrincipal = contexto =>
            {
                if (!contexto.Request.Path.Equals(rutaExacta, StringComparison.OrdinalIgnoreCase))
                    return revalidarOriginal(contexto);

                // Sin validar el stamp tampoco se renueva la cookie: el handler
                // decide la renovación deslizante ANTES de este evento, y
                // renovar aquí re-emitiría, sin comprobar nada, la cookie de
                // una cuenta desactivada o con el stamp rotado (con un
                // IssuedUtc nuevo que la deja pasar sin revalidar el
                // siguiente intervalo). La renovación se hace en la primera
                // petición que sí valida.
                contexto.ShouldRenew = false;
                return Task.CompletedTask;
            };

            // ShouldRenew = false en OnValidatePrincipal no basta: el handler ya pidió la renovación
            // deslizante en CheckForRefreshAsync, antes de ese evento, y se emitía igual la cookie con un
            // IssuedUtc nuevo (una copia revocada ganaba otro intervalo sin revalidar). La renovación
            // deslizante se cancela en su propio evento, para la misma ruta exacta.
            var deslizanteOriginal = options.Events.OnCheckSlidingExpiration;
            options.Events.OnCheckSlidingExpiration = contexto =>
            {
                if (!contexto.Request.Path.Equals(rutaExacta, StringComparison.OrdinalIgnoreCase))
                    return deslizanteOriginal(contexto);

                contexto.ShouldRenew = false;
                return Task.CompletedTask;
            };
        }
    }
}
