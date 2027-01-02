// Vocabulario común de los productores y suscriptores de la salida transaccional.
global using IEventoDominio = CaeManager.Application.BandejaSalida.IEventoDominio;
global using ISuscriptorDeEventos = CaeManager.Application.BandejaSalida.ISuscriptorEventoBandejaSalida;
global using RegistroDeEventos = CaeManager.Infrastructure.BandejaSalida.BandejaSalidaEventos;
using System.Net;
using CaeManager.Application.Comercial.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Application.DocumentosIa.Common;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Facturacion;
using CaeManager.Domain.Notificaciones;
using CaeManager.Domain.Plantillas;
using CaeManager.Domain.Incidencias;
using CaeManager.Domain.Proyectos;
using CaeManager.Domain.Soporte;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Domain.Subcontratas;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Vehiculos;
using CaeManager.Domain.Visitas;
using CaeManager.Application.Importacion;
using Microsoft.AspNetCore.Authentication;
using CaeManager.Infrastructure.Alertas;
using CaeManager.Infrastructure.AlertasOperativas;
using CaeManager.Infrastructure.AsistenteIa;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Configuracion;
using Amazon;
using Amazon.KeyManagementService;
using Amazon.S3;
using CaeManager.Infrastructure.Comercial;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Conversion;
using CaeManager.Infrastructure.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using CaeManager.Infrastructure.DocumentosIa;
using CaeManager.Infrastructure.Firmas;
using CaeManager.Infrastructure.Email;
using CaeManager.Infrastructure.FileStorage;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Importacion;
using CaeManager.Infrastructure.Inbound;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.Caducidades;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.Integraciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.Infrastructure.Plantillas;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http.Resilience;
using StackExchange.Redis;

namespace CaeManager.Infrastructure.DependencyInjection;

public static class InfrastructureServiceCollectionExtensions
{
    /// <summary>
    /// Regla A-1: el alta de un Documento de Empresa y la de un acceso de plataforma no se pierden el par entre sí.
    /// Registra la serialización y la transacción de Command de la que depende (TryAdd: si ya está registrada, se
    /// respeta). Exige un <see cref="CaeManagerDbContext"/> y un <see cref="ITenantActual"/> registrados; los contenedores
    /// de prueba que montan <c>AddApplication()</c> a mano lo llaman para no divergir del registro de producción.
    /// Registra también el candado del límite de Empresa propia (D-P11), del que depende el <c>ILimiteEmpresaPropia</c>
    /// que registra <c>AddApplication()</c>: es el mismo mecanismo sobre la misma transacción.
    /// </summary>
    public static IServiceCollection AddSerializacionAltasAcreditacionEmpresa(this IServiceCollection services)
    {
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions
            .TryAddScoped<ITransaccionDeComando, TransaccionDeComando>(services);
        services.AddScoped<CaeManager.Application.Documentos.Acreditacion.ISerializacionAltasAcreditacionEmpresa, SerializacionAltasAcreditacionEmpresa>();
        services.AddScoped<ICandadoTrabajador, CandadoTrabajador>();
        // El mismo candado, para quien solo trata con Centros y Asignaciones.
        services.AddScoped<CaeManager.Application.Asignaciones.ISerializacionAsignaciones>(proveedor =>
            proveedor.GetRequiredService<CaeManager.Application.Documentos.Acreditacion.ISerializacionAltasAcreditacionEmpresa>());
        services.AddScoped<CaeManager.Application.Empresas.ICandadoEmpresaPropia, CandadoEmpresaPropia>();
        return services;
    }

    private static void AgregarSuscriptor<T>(this IServiceCollection services)
        where T : class, ISuscriptorDeEventos =>
        services.AddScoped<ISuscriptorDeEventos, T>();

    internal static void AgregarAvisosSucesoInbound(this IServiceCollection services)
    {
        services.AddScoped<CaeManager.Application.Inbound.AccesoFisico.Presentes.IPropuestasAvisoSuceso, SucesosPreventivosCentro>();
        services.AgregarSuscriptor<CaeManager.Application.Inbound.AccesoFisico.Presentes.SuscriptorAvisosSuceso>();
    }

    internal static void AgregarCumplimientoInbound(this IServiceCollection services)
    {
        services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento.IEstadoCumplimientoInboundContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento.IEstadoCumplimientoInboundQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AgregarSuscriptor<CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento.SuscriptorCumplimientoInbound>();
        services.AddScoped<CaeManager.Infrastructure.Inbound.Cumplimiento.PublicadorCumplimientoInbound>();
    }

    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment entorno)
    {
        services.AddScoped<AuditoriaInterceptor>();
        services.AddScoped<TenantSelladoInterceptor>();
        services.AddScoped<TenantRlsConnectionInterceptor>();
        // Solo medición (Server-Timing): cuentan comandos y aperturas en el CosteCarga del scope.
        services.AddScoped<MedicionCosteComandosInterceptor>();
        services.AddSingleton(new CaeManager.Application.Inbound.Requisitos.EscrituraHistorialRequisitos(
            configuration.GetValue<bool>(CaeManager.Application.Inbound.Requisitos.EscrituraHistorialRequisitos.Clave)));
        services.AddSingleton(new EquivalenciasRequerimientosTec(configuration.GetValue<bool>(EquivalenciasRequerimientosTec.Clave)));
        services.AddScoped<MedicionCosteConexionesInterceptor>();
        services.AddScoped<CaeManager.Infrastructure.EstadoMaterializado.DetectorCambiosEstadoInterceptor>();
        services.AddScoped<CaeManager.Infrastructure.EstadoMaterializado.RecalculoEstadoEnLinea>();
        services.AddScoped<CaeManager.Infrastructure.EstadoMaterializado.ProcesadorColaEstadoMaterializado>();
        services.AddScoped<CaeManager.Infrastructure.EstadoMaterializado.CambioDeDiaEstadoMaterializado>();
        // Relleno automático de los Tenants sin versión, apagado por defecto: con el cotejo nocturno en main ya se puede
        // encender; encenderlo en producción lo decide Chris.
        services.Configure<CaeManager.Infrastructure.EstadoMaterializado.OpcionesEstadoMaterializado>(
            configuration.GetSection(CaeManager.Infrastructure.EstadoMaterializado.OpcionesEstadoMaterializado.Seccion));
        services.AddScoped<CaeManager.Application.EstadoMaterializado.ILectorMarcaRecalculandoEstado, CaeManager.Infrastructure.EstadoMaterializado.LectorMarcaRecalculandoEstado>();
        // Frescura (diseño § 5): avisos tras el COMMIT, el registro con que el escritor los anota y la versión del Tenant.
        services.AddScoped<CaeManager.Infrastructure.EstadoMaterializado.AvisoEstadoTrasConfirmarInterceptor>();
        services.AddScoped<CaeManager.Application.EstadoMaterializado.Frescura.IRegistroCambiosEstado,
            CaeManager.Infrastructure.EstadoMaterializado.RegistroCambiosEstado>();
        services.AddScoped<CaeManager.Application.EstadoMaterializado.Frescura.ILectorVersionEstadoTenant,
            CaeManager.Infrastructure.EstadoMaterializado.LectorVersionEstadoTenant>();
        // Singleton: guarda en memoria la clave del contexto RLS leída por base (P6).
        services.AddSingleton(sp => new Persistence.ContextoRls.FirmanteContextoRls(
            sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Persistence.ContextoRls.FirmanteContextoRls>>()));
        // Sin estado y sin dependencias: una sola instancia sirve.
        services.AddSingleton<ConcurrenciaOptimistaInterceptor>();
        services.AddScoped<TomaDeArchivoApuntadoInterceptor>();

        // La identidad administrativa del arranque, distinta de la del trafico
        // normal (ver FabricaContextoDeBootstrap).
        services.AddScoped<Persistence.FabricaContextoDeBootstrap>();

        services.AddDbContext<CaeManagerDbContext>((serviceProvider, options) =>
        {
            // CaeManagerDbRuntime es la conexión del TRÁFICO, con el rol
            // restringido cae_app_runtime (NOSUPERUSER NOBYPASSRLS, ver
            // deploy/bootstrap/roles-de-cluster.sql). Es el rol que hace que
            // las políticas de HabilitarRlsPostgres restrinjan de verdad: RLS
            // no aplica ni al propietario de la tabla ni a un superusuario, así
            // que conectar con CaeManagerDb —el rol propietario, `postgres` en
            // el compose de producción— deja RLS decorativa. Las migraciones
            // (Program.cs) siguen usando CaeManagerDb sin pasar por aquí: ese
            // rol necesita DDL que el de runtime no tiene.
            //
            // Fallo CERRADO. Antes esta caída al rol administrativo era
            // silenciosa y automática, así que una variable de entorno ausente
            // apagaba entera la segunda línea de aislamiento sin que nada lo
            // dijera — y el comentario que vivía aquí daba por hecho que la
            // conexión restringida no estaba puesta "en ningún entorno",
            // mientras deploy/local/.env.example la documenta como activa en
            // producción desde 2026-08-14. Dos afirmaciones contradictorias
            // sobre el mismo hecho es exactamente el estado en el que un
            // arranque tiene que negarse a adivinar.
            Persistence.ConfiguracionDeContexto.Aplicar(
                options, serviceProvider, ResolverCadenaDeTrafico(configuration, entorno));
        });

        services
            .AddIdentityCore<ApplicationUser>(opciones =>
            {
                opciones.Password.RequiredLength = 12;
                opciones.Password.RequireNonAlphanumeric = false;
                opciones.User.RequireUniqueEmail = true;
                opciones.SignIn.RequireConfirmedAccount = false;

                // Bloqueo temporal por intentos fallidos — solo surte efecto
                // porque Login.razor pasa lockoutOnFailure: true (hallazgo
                // P0-2 de Project-Hydra-Negocio/MATURITY_REVIEW.md: fuerza bruta sin
                // fricción). Ventana corta: frena un ataque de credenciales
                // sin dejar fuera medio día a un usuario legítimo que
                // tropieza con su gestor de contraseñas. La desactivación
                // manual de usuarios (LockoutEnd = MaxValue, Usuarios.razor)
                // sigue funcionando igual: es el mismo mecanismo con ventana
                // indefinida, y además corta las sesiones ya abiertas
                // (SignInManagerCuentaDesactivada; un bloqueo temporal, no).
                opciones.Lockout.MaxFailedAccessAttempts = 5;
                opciones.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
                opciones.Lockout.AllowedForNewUsers = true;
            })
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<CaeManagerDbContext>()
            // Detrás de AddEntityFrameworkStores, que registra el suyo con
            // TryAdd: los códigos de recuperación de 2FA se guardan con hash
            // (ver AlmacenUsuarios, P0-8), y las cuentas se encuentran antes de
            // que exista Tenant bajo la RLS de AspNetUsers (P1-M1).
            .AddUserStore<AlmacenUsuarios>()
            // Unicidad del nombre y del correo entre Tenants, aunque la otra
            // cuenta no sea visible bajo RLS (P1-M1).
            .AddUserValidator<ValidadorUnicidadGlobalCuenta>()
            .AddSignInManager<SignInManagerCuentaDesactivada>()
            .AddClaimsPrincipalFactory<TenantClaimsPrincipalFactory>()
            .AddDefaultTokenProviders()
            // Detrás de AddDefaultTokenProviders, con su mismo nombre: sustituye al proveedor del
            // autenticador de serie por uno en el que un código TOTP aceptado no vuelve a valer
            // (ASVS V2.8.4). Lo usan el login, el alta del autenticador y la reautenticación.
            .AddTokenProvider<ProveedorTotpDeUnSoloUso>(TokenOptions.DefaultAuthenticatorProvider)
            // Enlace «no he sido yo» del aviso de inicio de sesión inusual, con vigencia propia.
            .AddTokenProvider<CaeManager.Infrastructure.Seguridad.ProveedorTokenNoHeSidoYo>(CaeManager.Infrastructure.Seguridad.ProveedorTokenNoHeSidoYo.Nombre);

        services.AddScoped<IRegistroUltimoPasoTotp, RegistroUltimoPasoTotpPostgres>();

        services.AddSingleton(sp =>
        {
            using var scope = sp.GetRequiredService<IServiceScopeFactory>().CreateScope();
            return new VerificacionContrasenaFicticia(scope.ServiceProvider.GetRequiredService<IPasswordHasher<ApplicationUser>>());
        });

        // Vigencia de los tokens de restablecimiento y de activación. NO es
        // cosmética: el correo de "olvidé mi contraseña" lleva desde siempre
        // escrito que el enlace "caduca en 60 minutos", y su constante decía
        // ser "el valor por defecto de DataProtectorTokenProvider". No lo es —
        // el de Identity es UN DÍA, y esto no se configuraba en ninguna parte.
        // Es decir, la aplicación prometía una hora y daba veinticuatro: un
        // enlace reenviado o filtrado seguía abriendo la cuenta al día
        // siguiente, cuando el usuario creía que había caducado hacía mucho.
        //
        // Se alinea la configuración con lo prometido, y no al revés: entre
        // cambiar el texto y cambiar la vigencia, lo correcto es que el sistema
        // haga lo que dice, no que diga lo que hace.
        //
        // Si cambia la vigencia, actualizar también OlvideContrasena.MinutosCaducidad,
        // Usuarios.MinutosCaducidadActivacion y EnlacesPublicos.MinutosCaducidadActivacion.
        services.Configure<DataProtectionTokenProviderOptions>(
            opciones => opciones.TokenLifespan = TimeSpan.FromMinutes(60));

        // Inicios de sesión sospechosos: registro (con RLS del Tenant propietario
        // de la cuenta), detección, aviso, bloqueo por país (desactivado por
        // defecto) y retención de 12 meses. Ver VigilanciaInicioSesionService.
        services.Configure<CaeManager.Infrastructure.Seguridad.OpcionesInicioSesionSeguro>(
            configuration.GetSection(CaeManager.Infrastructure.Seguridad.OpcionesInicioSesionSeguro.Seccion));
        services.Configure<CaeManager.Infrastructure.Seguridad.OpcionesTokenNoHeSidoYo>(opciones => opciones.TokenLifespan =
            TimeSpan.FromDays(configuration.GetValue(CaeManager.Infrastructure.Seguridad.OpcionesInicioSesionSeguro.Seccion + ":DiasVigenciaEnlaceNoHeSidoYo", 7)));
        services.AddSingleton<CaeManager.Infrastructure.Seguridad.IGeolocalizadorIp, CaeManager.Infrastructure.Seguridad.GeolocalizadorIpDbIp>();
        services.AddSingleton(sp => new CaeManager.Application.Seguridad.InicioSesion.RafagaFallosPorIp(
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<CaeManager.Infrastructure.Seguridad.OpcionesInicioSesionSeguro>>().Value.Deteccion()));
        services.AddScoped<CaeManager.Infrastructure.Seguridad.IVigilanciaInicioSesion, CaeManager.Infrastructure.Seguridad.VigilanciaInicioSesionService>();
        services.AddHostedService<CaeManager.Infrastructure.Seguridad.PurgaIniciosSesionHostedService>();
        services.AddScoped<CaeManager.Infrastructure.Retencion.PurgaRegistrosCaducados>();
        services.AddHostedService<CaeManager.Infrastructure.Retencion.PurgaRegistrosCaducadosHostedService>();

        // Incidentes de seguridad sospechados (plano de Plataforma): señales de alta certeza,
        // registro por la función app_registrar_incidente_seguridad y alerta saliente al
        // guardia de TALVEG. Sin IncidentesSeguridad:UrlAlertaSaliente el canal es el nulo y la alerta
        // cae a IAlertaOperativa (Sentry); el incidente se registra igual. La configuración se valida
        // al arrancar (umbrales positivos, URL https).
        services.AddOptions<CaeManager.Application.Seguridad.Incidentes.OpcionesIncidentesSeguridad>()
            .Bind(configuration.GetSection(CaeManager.Application.Seguridad.Incidentes.OpcionesIncidentesSeguridad.Seccion))
            .Validate(o => o.Validar().Count == 0,
                "La sección IncidentesSeguridad no es válida: los umbrales tienen que ser positivos y UrlAlertaSaliente, una URL absoluta https.")
            .ValidateOnStart();
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(services, TimeProvider.System);
        if (string.IsNullOrWhiteSpace(configuration[CaeManager.Application.Seguridad.Incidentes.OpcionesIncidentesSeguridad.Seccion + ":UrlAlertaSaliente"]))
            services.AddSingleton<CaeManager.Application.Seguridad.Incidentes.ICanalAlertaIncidenteSeguridad, CaeManager.Infrastructure.Seguridad.Incidentes.CanalAlertaIncidenteSeguridadNulo>();
        else
        {
            services.AddHttpClient(CaeManager.Infrastructure.Seguridad.Incidentes.CanalAlertaIncidenteSeguridadHttp.NombreCliente,
                cliente => cliente.Timeout = TimeSpan.FromSeconds(15))
                // La URL lleva el token del canal: los registradores por defecto del HttpClient
                // escribirían la URI de cada petición en el log.
                .RemoveAllLoggers();
            services.AddSingleton<CaeManager.Application.Seguridad.Incidentes.ICanalAlertaIncidenteSeguridad, CaeManager.Infrastructure.Seguridad.Incidentes.CanalAlertaIncidenteSeguridadHttp>();
        }
        services.AddSingleton<CaeManager.Infrastructure.Seguridad.Incidentes.ColaAlertasIncidenteSeguridad>();
        services.AddSingleton<CaeManager.Application.Seguridad.Incidentes.IAlertaIncidenteSeguridad>(
            sp => sp.GetRequiredService<CaeManager.Infrastructure.Seguridad.Incidentes.ColaAlertasIncidenteSeguridad>());
        services.AddHostedService<CaeManager.Infrastructure.Seguridad.Incidentes.EnvioAlertasIncidenteSeguridadHostedService>();
        services.AddSingleton<CaeManager.Application.Seguridad.Incidentes.IRegistroIncidentesSeguridad, CaeManager.Infrastructure.Seguridad.Incidentes.RegistroIncidentesSeguridadEnBase>();
        services.AddSingleton<CaeManager.Application.Seguridad.Incidentes.SenalesIncidenteSeguridad>();
        services.AddSingleton<CaeManager.Application.Seguridad.Incidentes.ISenalesIncidenteSeguridad>(
            sp => sp.GetRequiredService<CaeManager.Application.Seguridad.Incidentes.SenalesIncidenteSeguridad>());
        services.AddSingleton<CaeManager.Application.Seguridad.Incidentes.IAlertasAplazadasIncidenteSeguridad>(
            sp => sp.GetRequiredService<CaeManager.Application.Seguridad.Incidentes.SenalesIncidenteSeguridad>());

        services.Configure<AzureAdOptions>(configuration.GetSection(AzureAdOptions.SeccionConfiguracion));
        services.AddTransient<IClaimsTransformation, RestriccionLoginLocalClaimsTransformation>();
        // Sin esto, la revalidación periódica de la cookie borra la marca de inicio por Microsoft.
        services.Configure<SecurityStampValidatorOptions>(RestriccionLoginLocalClaimsTransformation.ConservarMetodoLoginAlRevalidar);
        // Ni la marca del TOTP de la sesión, que exige la apertura de una Sesión Privilegiada.
        services.Configure<SecurityStampValidatorOptions>(SignInManagerCuentaDesactivada.ConservarMarcaTotpAlRevalidar);
        // Ni el identificador de sesión: sin él, la cookie renovada se rechaza en la revalidación siguiente.
        services.Configure<SecurityStampValidatorOptions>(SignInManagerCuentaDesactivada.ConservarSidAlRevalidar);
        // Ni la marca de inicio de sesión, que el alta del TOTP lee como autenticación reciente.
        services.Configure<SecurityStampValidatorOptions>(SignInManagerCuentaDesactivada.ConservarMarcaAutenticacionAlRevalidar);
        services.AddScoped<IRegistroSesionesUsuario, RegistroSesionesUsuario>();
        services.AddScoped<ISelloSeguridadCuenta, SelloSeguridadCuenta>();
        services.AddScoped<IVigenciaSesionCuenta, VigenciaSesionCuenta>();
        services.AddScoped<ILecturaCuentaPropia, LecturaCuentaPropia>();
        services.AddScoped<IdentidadParaUnaDecision>();
        services.AddScoped<AperturaIdentidadParaUnaDecision>();
        services.AddScoped<IPreferenciasCuentaPropia, PreferenciasCuentaPropia>();

        // Llavero de Data Protection: ruta, cifrado en reposo (certificado o KMS)
        // y llavero compartido en S3. Ver RegistroDataProtection.
        services.AgregarDataProtectionDeCaeManager(configuration, entorno);

        // Backplane de SignalR (P3-30 de Project-Hydra-Negocio/MATURITY_REVIEW.md).
        // AddSignalR() aquí y AddInteractiveServerComponents() en Program.cs
        // (Web) apuntan al mismo registro interno — el orden entre ambas
        // llamadas no importa. Apagado por defecto: sin Redis provisionado,
        // SignalR sigue con su backplane en memoria del proceso (correcto
        // para una sola réplica).
        var opcionesSignalRRedis = new SignalRRedisOptions();
        configuration.GetSection(SignalRRedisOptions.SeccionConfiguracion).Bind(opcionesSignalRRedis);
        services.Configure<SignalRRedisOptions>(
            configuration.GetSection(SignalRRedisOptions.SeccionConfiguracion));

        services.AvisarSiConfiguracionAMedias(SignalRRedisOptions.SeccionConfiguracion, opcionesSignalRRedis,
            "El backplane de Redis para SignalR NO se ha registrado y sigue el de memoria del proceso: correcto con una sola réplica; " +
            "con varias, un circuito de Blazor Server puede perderse si el balanceador cambia de réplica.");

        if (opcionesSignalRRedis.EstaConfigurado)
        {
            services.AddSignalR().AddStackExchangeRedis(opcionesSignalRRedis.CadenaConexion!, opciones =>
                opciones.Configuration.ChannelPrefix = RedisChannel.Literal("CaeManager"));

            services.AddHostedService<VerificacionSignalRRedisHostedService>();
        }

        // Primer conector de integración (P3-33 de Project-Hydra-Negocio/MATURITY_REVIEW.md
        // — Microsoft 365, correo bidireccional para Comunicaciones, ver
        // Project-Hydra-Negocio/tecnico/ARQUITECTURA-INTEGRACIONES.md § 12). Apagado por defecto: sin App
        // Registration de Entra ID, el endpoint de conectar buzón devuelve
        // un error explícito en vez de arrancar un flujo OAuth roto — el
        // resto de Comunicaciones (bandeja con datos sembrados) sigue
        // funcionando igual.
        var opcionesMicrosoft365 = new Microsoft365GraphOptions();
        configuration.GetSection(Microsoft365GraphOptions.SeccionConfiguracion).Bind(opcionesMicrosoft365);
        services.Configure<Microsoft365GraphOptions>(configuration.GetSection(Microsoft365GraphOptions.SeccionConfiguracion));

        // El contrato se entrega siempre detrás de la guarda de envío (C-04, ver EnvioCorreoOptions).
        services.AddHttpClient<Microsoft365GraphClient>(
                cliente => cliente.Timeout = Timeout.InfiniteTimeSpan)
            // Los registradores de la factoría usan la URI de transporte, con el correo del buzón compartido.
            .RemoveAllLoggers()
            .AplicarResilienciaHttpSinRepetirEnvios(TimeSpan.FromSeconds(30));
        services.AddTransient<CaeManager.Application.Integraciones.IMicrosoft365GraphClient>(sp =>
            ActivatorUtilities.CreateInstance<GuardaEnvioMicrosoft365GraphClient>(sp, sp.GetRequiredService<Microsoft365GraphClient>()));

        if (opcionesMicrosoft365.EstaConfigurado)
        {
            services.AddHostedService<IngestaWebhookHostedService>();
            services.AddHostedService<RenovacionSuscripcionWebhookHostedService>();
            services.AddHostedService<ReintentoVerificacionIdentidadBuzonHostedService>();
            services.AddHostedService<RecuperacionHuecoCorreoHostedService>();
        }

        // Fuera del if: también lee los adjuntos que llegan por WhatsApp. Inactivo mientras
        // LecturaVegaAdjunto:Activa (interruptor propio) o ExtraccionDocumentoAdjunto:Activa (compartida con F-05)
        // estén apagadas, ambas por defecto: entonces no enumera ningún Tenant (DN-K, D1 (a)).
        services.AddHostedService<CaeManager.Infrastructure.Comunicaciones.LecturaVegaAdjuntosHostedService>();

        // Configuración a medias (p. ej. una sola de las dos rutas del certificado): los
        // servicios de arriba no se registran y, sin este aviso, nada lo diría. Va por el
        // mecanismo genérico, como el resto de gates; solo mira y avisa.
        services.AvisarSiConfiguracionAMedias(Microsoft365GraphOptions.SeccionConfiguracion, opcionesMicrosoft365,
            "La ingesta de correo y la renovación de la suscripción NO se han registrado: las suscripciones de Graph " +
            "ya creadas caducarán en unos 3 días sin renovarse y el correo de los buzones conectados dejará de entrar.");

        // Certificado configurado: adelanta al arranque que el PEM no se puede leer (configuración
        // completa e inservible: no es un gate «a medias», por eso no va por el mecanismo genérico).
        // Solo UsaCertificado: con la disyunción de antes, una configuración a medias registraría
        // también este servicio y el aviso saldría dos veces.
        if (opcionesMicrosoft365.UsaCertificado)
            services.AddHostedService<AvisoConfiguracionMicrosoft365HostedService>();

        // Retención del payload crudo de EventoWebhook (auditoría módulo 6):
        // registrado siempre, no solo si Microsoft365 está configurado —
        // redacta eventos de cualquier proveedor (WhatsApp incluido). Apagada
        // por defecto (ver RetencionEventosWebhookOptions), mismo criterio
        // que RetencionDatosOptions.
        services.Configure<RetencionEventosWebhookOptions>(
            configuration.GetSection(RetencionEventosWebhookOptions.SeccionConfiguracion));
        services.AddHostedService<RedaccionPayloadWebhookHostedService>();

        // Aviso al Administrador de los eventos Retenidos fuera de ese mismo plazo:
        // registrado siempre y ajeno al interruptor de la redacción.
        services.AddHostedService<AvisoCorreoRetenidoHostedService>();

        // Particiones mensuales futuras de la auditoría (P1-M2): siempre
        // registrado; sin él, los eventos acaban en la partición por defecto.
        services.AddHostedService<ParticionesEventosHostedService>();

        // Segundo conector de mensajería: WhatsApp Cloud API (Meta). Mismo
        // patrón "inerte por defecto": sin AppSecret/VerifyToken no se
        // registra el consumidor y el webhook rechaza todo. El cliente HTTP
        // se registra siempre (las pantallas de configuración lo necesitan
        // para validar el alta aunque el webhook aún no esté configurado).
        var opcionesWhatsApp = new WhatsAppCloudApiOptions();
        configuration.GetSection(WhatsAppCloudApiOptions.SeccionConfiguracion).Bind(opcionesWhatsApp);
        services.Configure<WhatsAppCloudApiOptions>(configuration.GetSection(WhatsAppCloudApiOptions.SeccionConfiguracion));

        services.AddHttpClient<CaeManager.Application.Integraciones.IWhatsAppCloudApiClient, WhatsAppCloudApiClient>(
                cliente => cliente.Timeout = Timeout.InfiniteTimeSpan)
            // S-C-3: nunca seguir redirecciones con el Bearer de la línea.
            .ConfigurePrimaryHttpMessageHandler(WhatsAppCloudApiClient.CrearManejadorSinRedirecciones)
            .AplicarResilienciaHttpSinRepetirEnvios(TimeSpan.FromSeconds(30));

        services.AvisarSiConfiguracionAMedias(WhatsAppCloudApiOptions.SeccionConfiguracion, opcionesWhatsApp,
            "La ingesta del webhook de WhatsApp NO se ha registrado y el webhook rechaza todo: los mensajes de las líneas conectadas no entran.");

        if (opcionesWhatsApp.EstaConfigurado)
            services.AddHostedService<IngestaWebhookWhatsAppHostedService>();

        // Conector de la API oficial de CTAIMACAE.net. Se registra siempre: si llama o no lo decide la
        // puerta (OperacionesConectorPlataformaCae), y el interruptor del proveedor nace apagado. Sin
        // redirecciones, porque la clave va en una cabecera que .NET reenviaría; sin el pipeline de
        // resiliencia, porque el alta no es idempotente del otro lado; y con todas las cabeceras tachadas
        // en el log del HttpClient. Se tacha con un predicado y no con una lista: desde .NET 9 el valor por
        // defecto ya tacha todas, y RedactLoggedHeaders(lista) sustituye ese predicado y dejaría en claro
        // las demás (Set-Cookie, Location, Ocp-Apim-Trace-Location...).
        services.AddOptions<CaeManager.Infrastructure.Integraciones.ConectoresPlataformaCae.Ctaima.CtaimaCaeOptions>()
            .Bind(configuration.GetSection(CaeManager.Infrastructure.Integraciones.ConectoresPlataformaCae.Ctaima.CtaimaCaeOptions.SeccionConfiguracion))
            .Validate(o => o.EsValida(), "Integraciones:CtaimaCae necesita una UrlBase HTTPS absoluta acabada en barra y un TimeoutSegundos entre 1 y 120.")
            .ValidateOnStart();
        services.AddHttpClient<CaeManager.Infrastructure.Integraciones.ConectoresPlataformaCae.Ctaima.CtaimaCaeClient>((sp, cliente) =>
            {
                var opcionesCtaima = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<
                    CaeManager.Infrastructure.Integraciones.ConectoresPlataformaCae.Ctaima.CtaimaCaeOptions>>().Value;
                cliente.Timeout = TimeSpan.FromSeconds(opcionesCtaima.TimeoutSegundos);
                cliente.MaxResponseContentBufferSize = CaeManager.Infrastructure.Integraciones.ConectoresPlataformaCae.Ctaima.CtaimaCaeClient.TamanoMaximoRespuesta;
            })
            .ConfigurePrimaryHttpMessageHandler(CaeManager.Infrastructure.Integraciones.ConectoresPlataformaCae.Ctaima.CtaimaCaeClient.CrearManejadorSinRedirecciones)
            .RedactLoggedHeaders(_ => true);
        services.AddTransient<CaeManager.Application.Integraciones.ConectoresPlataformaCae.IConectorPlataformaCae,
            CaeManager.Infrastructure.Integraciones.ConectoresPlataformaCae.Ctaima.ConectorCtaimaCae>();

        // Conector de la API pública de dokify, de solo lectura. Se registra siempre: si llama o no lo decide la puerta, y
        // el interruptor del proveedor nace apagado. Sin redirecciones; sin el pipeline de resiliencia, porque no constan
        // los límites de uso; con todas las cabeceras tachadas en el log del HttpClient (RedactLoggedHeaders con predicado,
        // no con lista, como en el de CTAIMACAE.net) y, además, sin el registro del HttpClient: el CIF o NIF por el que se
        // pregunta va en la ruta, y su traza de petición la escribiría.
        services.AddOptions<CaeManager.Infrastructure.Integraciones.ConectoresPlataformaCae.Dokify.DokifyOptions>()
            .Bind(configuration.GetSection(CaeManager.Infrastructure.Integraciones.ConectoresPlataformaCae.Dokify.DokifyOptions.SeccionConfiguracion))
            .Validate(o => o.EsValida(), "Integraciones:Dokify necesita una UrlBase HTTPS absoluta acabada en barra, un TimeoutSegundos entre 1 y 120 y un EsquemaAutorizacion de letras.")
            .ValidateOnStart();
        services.AddHttpClient<CaeManager.Infrastructure.Integraciones.ConectoresPlataformaCae.Dokify.DokifyClient>((sp, cliente) =>
            {
                var opcionesDokify = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<
                    CaeManager.Infrastructure.Integraciones.ConectoresPlataformaCae.Dokify.DokifyOptions>>().Value;
                cliente.Timeout = TimeSpan.FromSeconds(opcionesDokify.TimeoutSegundos);
                cliente.MaxResponseContentBufferSize = CaeManager.Infrastructure.Integraciones.ConectoresPlataformaCae.Dokify.DokifyClient.TamanoMaximoRespuesta;
            })
            .ConfigurePrimaryHttpMessageHandler(CaeManager.Infrastructure.Integraciones.ConectoresPlataformaCae.Dokify.DokifyClient.CrearManejadorSinRedirecciones)
            .RedactLoggedHeaders(_ => true)
            .RemoveAllLoggers();
        services.AddTransient<CaeManager.Application.Integraciones.ConectoresPlataformaCae.IConectorPlataformaCae,
            CaeManager.Infrastructure.Integraciones.ConectoresPlataformaCae.Dokify.ConectorDokify>();

        // F3b: IClienteRepository/ClienteRepository e
        // ISubcontrataRepository/SubcontrataRepository retirados — Cliente y
        // Subcontrata pasan a ser Empresa contraparte (EsPropia=false), ver
        // Empresa.CrearComoCliente/CrearComoSubcontrata. F3c (2026-08-28)
        // retiró además las tablas Clientes/Subcontratas y sus tipos de
        // dominio: ya no existe ninguna fuente legacy que registrar aquí.
        services.AddScoped<IEmpresaRepository, EmpresaRepository>();
        services.AddScoped<ICredencialAccesoEmpresaRepository, CredencialAccesoEmpresaRepository>();
        services.AddScoped<ICatalogoTrabajadoresEmpresaRepository, CatalogoTrabajadoresEmpresaRepository>();
        services.AddScoped<IPlataformaCaeClienteEmpresarialRepository, PlataformaCaeClienteEmpresarialRepository>();
        services.AddScoped<IVerificacionExternaSubcontrataRepository, VerificacionExternaSubcontrataRepository>();
        services.AddScoped<IRelacionEmpresarialRepository, RelacionEmpresarialRepository>();
        services.AddScoped<CaeManager.Application.RelacionesEmpresariales.IGuardDeCierreDeArista,
            CaeManager.Application.RelacionesEmpresariales.GuardDeCierreDeArista>();
        services.AddScoped<ICredencialAccesoSubcontrataRepository, CredencialAccesoSubcontrataRepository>();
        services.AddScoped<CaeManager.Domain.Blindaje42.ISolicitudCertificacionTgssRepository, SolicitudCertificacionTgssRepository>();
        services.AddScoped<ICentroRepository, CentroRepository>();
        services.AddScoped<ICentroAliasRepository, CentroAliasRepository>();
        services.AddScoped<ICanalGestionDocumentalRepository, CanalGestionDocumentalRepository>();
        services.AddScoped<ITrabajadorRepository, TrabajadorRepository>();
        services.AddScoped<IDeteccionTrabajadorRepository, DeteccionTrabajadorRepository>();
        services.AddScoped<ITipoDocumentoRepository, TipoDocumentoRepository>();
        services.AddScoped<ITipoDocumentoCentroRepository, TipoDocumentoCentroRepository>();
        services.AddScoped<IConfiguracionIaDocumentoClienteRepository, ConfiguracionIaDocumentoClienteRepository>();
        services.AddScoped<IToleranciaDocumentoClienteEmpresarialRepository, ToleranciaDocumentoClienteEmpresarialRepository>();
        services.AddScoped<IRevisionIaDocumentoRepository, RevisionIaDocumentoRepository>();
        services.AddScoped<IAprobacionDocumentoRepository, AprobacionDocumentoRepository>();
        services.AddScoped<IFirmaDigitalDocumentoRepository, FirmaDigitalDocumentoRepository>();
        services.AddScoped<IFirmaEnCampoDocumentoRepository, FirmaEnCampoDocumentoRepository>();
        services.AddScoped<IFirmaGuardadaUsuarioRepository, FirmaGuardadaUsuarioRepository>();
        services.AddScoped<ISelloEmpresaRepository, SelloEmpresaRepository>();
        services.AddScoped<IPlantillaDocumentoRepository, PlantillaDocumentoRepository>();
        services.AddScoped<IPlantillaDocumentoVersionRepository, PlantillaDocumentoVersionRepository>();
        services.AddScoped<IDocumentoGeneradoRepository, DocumentoGeneradoRepository>();
        services.AddScoped<ILoteGeneracionDocumentoRepository, LoteGeneracionDocumentoRepository>();
        services.AddScoped<IItemGeneracionDocumentoRepository, ItemGeneracionDocumentoRepository>();
        services.AddSingleton<IRellenadorPlantillaPdfService, RellenadorPlantillaPdfEnProcesoAparte>();
        services.AddSingleton<IExtractorCamposAcroFormService, ExtractorCamposAcroFormEnProcesoAparte>();
        services.AddSingleton<IMedidorPaginasPdf, MedidorPaginasPdfEnProcesoAparte>();
        services.AddScoped<IVerificacionDocumentoOficialRepository, VerificacionDocumentoOficialRepository>();
        services.AddScoped<IExtraccionIaCacheRepository, ExtraccionIaCacheRepository>();
        services.AddScoped<IAuditoriaExtraccionIaRepository, AuditoriaExtraccionIaRepository>();
        services.AddOptions<CaeManager.Application.DocumentosIa.LimitesLecturasIaOptions>()
            .Bind(configuration.GetSection(CaeManager.Application.DocumentosIa.LimitesLecturasIaOptions.SeccionConfiguracion))
            .Validate(o => o.EsValida(), "El tope diario de lecturas con IA por Tenant debe ser positivo.")
            .ValidateOnStart();
        services.AddSingleton<CaeManager.Infrastructure.DocumentosIa.AvisosTopeLecturasIa>();
        services.AddScoped<CaeManager.Application.DocumentosIa.IReservaLecturasIa, CaeManager.Infrastructure.DocumentosIa.ReservaLecturasIa>();
        services.AddSingleton<CaeManager.Infrastructure.HerramientasPdf.LectorPdfEnProcesoAparte>();
        services.AddSingleton<IClasificadorDocumentoService, ClasificadorDocumentoEnProcesoAparte>();
        services.AddSingleton<IExtractorTextoDigitalService, ExtractorTextoDigitalEnProcesoAparte>();
        services.AddSingleton<ILocalizadorFirmasPdf, LocalizadorFirmasPdfEnProcesoAparte>();
        services.AddSingleton<CaeManager.Application.Trabajadores.Extraccion.IExtractorPalabrasPdf, ExtractorPalabrasPdfEnProcesoAparte>();
        // Unir y Dividir ocupan el turno entero. Las subidas se reparten ese mismo turno y su límite de montón.
        services.AddSingleton(new CaeManager.Infrastructure.HerramientasPdf.OpcionesProcesoHerramientasPdf
        {
            TurnosSubida = Math.Clamp(configuration.GetValue("HerramientasPdf:TurnosSubida", 2), 1, 4),
        });
        services.AddSingleton<CaeManager.Application.Common.ICombinadorPdfSubida, CaeManager.Infrastructure.HerramientasPdf.CombinadorPdfSubida>();
        services.AddSingleton(new CaeManager.Infrastructure.HerramientasPdf.LimitadorProcesosAislados(capacidad: 1));
        services.AddSingleton<CaeManager.Infrastructure.HerramientasPdf.ILanzadorProcesoAislado, CaeManager.Infrastructure.HerramientasPdf.LanzadorProcesoAislado>();
        services.AddSingleton<CaeManager.Application.HerramientasPdf.IUnidorPdf, CaeManager.Infrastructure.HerramientasPdf.UnidorPdfEnProcesoAparte>();
        services.AddSingleton<CaeManager.Application.HerramientasPdf.IDivisorPdf, CaeManager.Infrastructure.HerramientasPdf.DivisorPdfEnProcesoAparte>();
        services.AddSingleton<CaeManager.Application.HerramientasPdf.IProcesadorFotosPdf, CaeManager.Infrastructure.HerramientasPdf.SkiaPdfSharpProcesadorFotosPdf>();
        services.AddSingleton<IRasterizadorPaginasPdfService, RasterizadorPaginasPdfEnProcesoAparte>();
        services.AddSingleton(AlmacenConfianzaFirmas.AdministracionEspanola());
        services.AddSingleton<IVerificadorFirmaPdfService, VerificadorFirmaPdfService>();
        services.AddSingleton<IEstampadoFirmaEnCampoPdfService, EstampadoFirmaEnCampoEnProcesoAparte>();
        services.AddSingleton<IConversorImagenSelloService, SkiaConversorImagenSelloService>();
        services.AddSingleton<IConversorLogoTenantService, CaeManager.Infrastructure.Tenants.SkiaConversorLogoTenantService>();
        services.AddScoped<INotificacionUsuarioRepository, NotificacionUsuarioRepository>();
        services.AddScoped<IDocumentoRepository, DocumentoRepository>();
        services.AddScoped<IAsignacionRepository, AsignacionRepository>();
        services.AddScoped<IVisitaRepository, VisitaRepository>();
        services.AddScoped<IVisitaTrabajadorRepository, VisitaTrabajadorRepository>();
        services.AddScoped<IVehiculoRepository, VehiculoRepository>();
        services.AddScoped<IParametroSistemaRepository, ParametroSistemaRepository>();
        services.AddScoped<CaeManager.Application.Tenants.ICatalogoInicialTenant, CaeManager.Infrastructure.Persistence.Seed.CatalogoInicialTenant>();
        services.AddScoped<IEstadoAutomatizacionRepository, EstadoAutomatizacionRepository>();
        services.AddScoped<CaeManager.Infrastructure.Configuracion.IRegistroAutomatizacionesService, CaeManager.Infrastructure.Configuracion.RegistroAutomatizacionesService>();
        services.AddScoped<CaeManager.Domain.Importacion.IHistorialImportacionRepository, HistorialImportacionRepository>();
        services.AddScoped<CaeManager.Domain.Importacion.IOperacionImportacionRepository, OperacionImportacionRepository>();
        services.AddScoped<CaeManager.Domain.Reportes.IHistorialInformeRepository, HistorialInformeRepository>();
        services.AddScoped<CaeManager.Domain.BusquedaGlobal.IEventoRecienteUsuarioRepository, CaeManager.Infrastructure.Persistence.Repositories.EventoRecienteUsuarioRepository>();
        services.AddScoped<ITarifaClienteRepository, TarifaClienteRepository>();
        services.AddScoped<IProyectoRepository, ProyectoRepository>();
        services.AddScoped<IProyectoTecnicoRepository, ProyectoTecnicoRepository>();
        services.AddScoped<IProyectoRequisitoRepository, ProyectoRequisitoRepository>();
        services.AddScoped<CaeManager.Domain.Inbound.ContratosAcceso.IContratoAccesoRepository, ContratoAccesoRepository>();
        services.AddScoped<CaeManager.Domain.Inbound.ContratosAcceso.IInvitacionAltaTecRepository, InvitacionAltaTecRepository>();
        services.AddScoped<CaeManager.Application.Inbound.PerfilesTrabajador.ILecturaPerfilAsignado, LecturaPerfilAsignadoEnBase>();
        services.AddScoped<CaeManager.Domain.Inbound.PerfilesTrabajador.IPerfilTrabajadorRepository, PerfilTrabajadorRepository>();
        services.AddScoped<CaeManager.Domain.Inbound.PerfilesTrabajador.ICorreccionPerfilTrabajadorRepository, CorreccionPerfilTrabajadorRepository>();
        services.AddScoped<CaeManager.Domain.Inbound.ConsentimientoLectura.IConsentimientoLecturaRepository, ConsentimientoLecturaRepository>();
        services.AddScoped<CaeManager.Domain.Inbound.ConsentimientoLectura.IDecisionesTenantTecRepository, DecisionesTenantTecRepository>();
        services.AddScoped<CaeManager.Application.Inbound.ConsentimientoLectura.IPropuestasSubcontratacionTec, PropuestasSubcontratacionTec>();
        services.AddScoped<CaeManager.Domain.Inbound.ControlAcceso.IUsuarioControlAccesoCentroRepository, UsuarioControlAccesoCentroRepository>();
        services.AddScoped<IPlantillaRequisitosEventoRepository, PlantillaRequisitosEventoRepository>();
        services.AddScoped<CaeManager.Domain.Tenants.ITenantRepository, TenantRepository>();
        services.AddScoped<CaeManager.Domain.Tenants.ICifPropietarioTenantRepository, CifPropietarioTenantRepository>();
        services.AddScoped<IDelegacionTenantRepository, DelegacionTenantRepository>();
        services.AddScoped<CaeManager.Domain.VigilanciaNormativa.IAvisoRevisionNormativaRepository, CaeManager.Infrastructure.Persistence.Repositories.AvisoRevisionNormativaRepository>();
        services.AddScoped<CaeManager.Application.VigilanciaNormativa.IVigilanciaNormativaQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Calendario.ICalendarioLaboralQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Inbound.CatalogoBase.ICatalogoBaseQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Inbound.Requisitos.IPlantillasRequisitosQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Inbound.Comercial.ILineaInboundQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Comercial.LineaOutbound.ILineaOutboundQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Domain.Inbound.Requisitos.IPlantillaRequisitosRepository, PlantillaRequisitosRepository>();
        services.AddScoped<CaeManager.Domain.Inbound.Requisitos.IExcepcionRequisitoRepository, ExcepcionRequisitoRepository>();
        services.AddScoped<CaeManager.Domain.Inbound.Requisitos.IAjusteRequisitoContratoRepository, AjusteRequisitoContratoRepository>();
        services.AddScoped<CaeManager.Domain.Inbound.ContratosAcceso.IActividadContratoRepository, ActividadContratoRepository>();
        services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.Excepciones.ISolicitudesExcepcionAcceso, SolicitudesExcepcionAcceso>();
        services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.Riesgos.IRiesgosContrato, RiesgosContrato>();
        services.AddScoped<IAsignacionOperadorDelegadoRepository, AsignacionOperadorDelegadoRepository>();
        services.AddScoped<CaeManager.Domain.Operaciones.ISolicitudIncorporacionCarteraRepository, SolicitudIncorporacionCarteraRepository>();
        services.AddScoped<CaeManager.Domain.Tenants.IEncargoAdministracionRepository, EncargoAdministracionRepository>();
        services.AddScoped<CaeManager.Domain.Comercial.IProductoContratadoRepository, ProductoContratadoRepository>();
        services.AddScoped<CaeManager.Domain.Operaciones.IPropuestaApoyoCarteraRepository, PropuestaApoyoCarteraRepository>();
        services.AddScoped<IPreferenciaDashboardUsuarioRepository, PreferenciaDashboardUsuarioRepository>();
        services.AddScoped<IFiltroGuardadoRepository, FiltroGuardadoRepository>();
        services.AddScoped<IOrdenCajasFichaRepository, OrdenCajasFichaRepository>();
        services.AddScoped<IRegistroActividadSoporteRepository, RegistroActividadSoporteRepository>();
        // Issue #2001: sustituye al valor por defecto de AddApplication (que dice «no registrado»).
        services.AddScoped<CaeManager.Application.Plataforma.IRegistroLecturaSesionPrivilegiada,
            CaeManager.Infrastructure.Plataforma.RegistroLecturaSesionPrivilegiada>();
        services.AddScoped<IRegistroAccesoDocumentoSensibleRepository, RegistroAccesoDocumentoSensibleRepository>();
        services.AddScoped<IRegistroAccesoDatoSensibleRepository, RegistroAccesoDatoSensibleRepository>();
        services.AddScoped<CaeManager.Domain.Retencion.ISolicitudPurgaRepository, SolicitudPurgaRepository>();
        services.AddScoped<CaeManager.Application.Configuracion.IBloqueoPlazosConservacion, BloqueoPlazosConservacion>();
        services.AddScoped<CaeManager.Application.Configuracion.LecturaPlazosConservacion>();
        services.AddScoped<CaeManager.Application.Retencion.DeteccionPurgaService>();
        services.AddScoped<CaeManager.Application.Retencion.EjecucionPurgaService>();
        services.AgregarSuscriptor<ComprobarObjetivoPurga>();
        services.AddScoped<CaeManager.Application.Retencion.IEnmascaradoAuditoriaTrabajadorAnonimizado,
            CaeManager.Infrastructure.Auditing.EnmascaradoAuditoriaTrabajadorAnonimizado>();
        services.AddScoped<IIncidenciaRepository, IncidenciaRepository>();
        services.AddScoped<IConversacionRepository, ConversacionRepository>();
        services.AddScoped<CaeManager.Domain.Integraciones.IMensajesExternosIngeridos, ConversacionRepository>();
        services.AddScoped<IMacroRespuestaRepository, MacroRespuestaRepository>();
        services.AddScoped<ISugerenciaVisitaCorreoRepository, SugerenciaVisitaCorreoRepository>();
        services.AddScoped<CaeManager.Domain.Comunicaciones.IEventoConversacionRepository, EventoConversacionRepository>();
        services.AddScoped<CaeManager.Domain.Comunicaciones.INotaInternaConversacionRepository, NotaInternaConversacionRepository>();
        services.AddScoped<CaeManager.Domain.Comunicaciones.IAdjuntoMensajeRepository, AdjuntoMensajeRepository>();
        services.AddScoped<CaeManager.Application.Comunicaciones.Deteccion.IAlertaCriticaRepository, AlertaCriticaRepository>();
        services.AddScoped<CaeManager.Application.Comunicaciones.Deteccion.ICoordinadoresQueVenConversacion, CaeManager.Infrastructure.Comunicaciones.CoordinadoresQueVenConversacion>();
        services.AddScoped<CaeManager.Application.Comunicaciones.Deteccion.AlertaCriticaService>();
        services.AddScoped<CaeManager.Application.Comunicaciones.Deteccion.IAlertaCriticaService>(sp => sp.GetRequiredService<CaeManager.Application.Comunicaciones.Deteccion.AlertaCriticaService>());
        services.AddScoped<CaeManager.Application.Comunicaciones.AlertasCriticas.AccesoAlertaCritica>();
        services.Configure<CaeManager.Application.Comunicaciones.Deteccion.AlertasCriticasOptions>(configuration.GetSection(CaeManager.Application.Comunicaciones.Deteccion.AlertasCriticasOptions.Seccion));
        services.AddHttpClient<CaeManager.Application.Comunicaciones.Deteccion.ISegundaOpinionCriticaIa, AnthropicSegundaOpinionCriticaIa>(
                cliente => cliente.Timeout = Timeout.InfiniteTimeSpan)
            .AplicarResilienciaHttpIa(CaeManager.Infrastructure.AsistenteIa.PlazosAnthropic.SegundaOpinionCritica);
        services.AddScoped<CaeManager.Domain.Comunicaciones.IPropuestaRecordatorioConversacionRepository, PropuestaRecordatorioConversacionRepository>();
        services.AddScoped<CaeManager.Domain.AsistenteIa.ITareaAsistenteRepository, TareaAsistenteRepository>();
        services.AddScoped<CaeManager.Domain.Telemetria.IRegistroTiempoGestionRepository, RegistroTiempoGestionRepository>();
        services.AddScoped<CaeManager.Domain.Documentos.IAcreditacionDocumentoPlataformaRepository, AcreditacionDocumentoPlataformaRepository>();
        services.AddScoped<CaeManager.Domain.Cumplimiento.IAceptacionTerminosRepository, AceptacionTerminosRepository>();
        services.AddScoped<CaeManager.Domain.Cumplimiento.IAceptacionContractualTenantRepository, AceptacionContractualTenantRepository>();
        services.AddSingleton<CaeManager.Application.Cumplimiento.AceptacionContractual.ICatalogoDocumentosContractuales, CaeManager.Infrastructure.Cumplimiento.CatalogoDocumentosContractuales>();
        services.AddScoped<CaeManager.Domain.Cumplimiento.IInstruccionTratamientoIaTenantPropietarioRepository, InstruccionTratamientoIaTenantPropietarioRepository>();
        services.AddScoped<CaeManager.Domain.Cumplimiento.Subencargados.ISubencargadoRepository, SubencargadoRepository>();
        services.AddScoped<CaeManager.Domain.Reclamaciones.IReclamacionDocumentalRepository, ReclamacionDocumentalRepository>();
        services.AddScoped<CaeManager.Domain.Reclamaciones.IEnvioReclamacionRepository, EnvioReclamacionRepository>();
        services.AddScoped<CaeManager.Domain.Tenants.IContactoSeguridadTenantRepository, ContactoSeguridadTenantRepository>();
        services.AddScoped<CaeManager.Domain.Tenants.IConcesionCapacidadTenantRepository, ConcesionCapacidadTenantRepository>();
        services.AddScoped<CaeManager.Domain.DerechosInteresado.ISolicitudDerechoInteresadoRepository, SolicitudDerechoInteresadoRepository>();
        services.AddScoped<CaeManager.Application.DerechosInteresado.IAlertasPlazoDerechos,
            CaeManager.Application.DerechosInteresado.AlertasPlazoDerechos>();
        // Capacidades del Tenant (decisión D-3 del 2026-11-15): quién resuelve derechos del interesado.
        services.AddScoped<CaeManager.Application.CapacidadesTenant.IAutoridadCapacidadesTenant,
            CaeManager.Application.CapacidadesTenant.AutoridadCapacidadesTenant>();
        services.AddScoped<CaeManager.Application.Reclamaciones.IReclamacionesQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Domain.Contactos.IContactoAgendaRepository, ContactoAgendaRepository>();
        services.AddScoped<INombresDeEmpresaPropia, CaeManager.Application.Contactos.NombresDeEmpresaPropia>();
        services.AddScoped<CaeManager.Application.Contactos.IContactosAgendaQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Domain.Comunicaciones.ISugerenciaGestionCorreoRepository, SugerenciaGestionCorreoRepository>();
        services.AddScoped<CaeManager.Domain.Comunicaciones.IDetalleSugerenciaGestionCorreoRepository, DetalleSugerenciaGestionCorreoRepository>();
        services.AddScoped<CaeManager.Domain.Comunicaciones.ISolicitudPrioridadDocumentoRepository, SolicitudPrioridadDocumentoRepository>();
        services.AddScoped<CaeManager.Domain.Comunicaciones.IClasificacionRuidoMensajeRepository, ClasificacionRuidoMensajeRepository>();
        services.AddScoped<CaeManager.Domain.Comunicaciones.IClasificacionRuidoDetalleGestionRepository, ClasificacionRuidoDetalleGestionRepository>();
        services.AddScoped<CaeManager.Domain.Comunicaciones.IUltimoResumenNotificacionPlataformaRepository, UltimoResumenNotificacionPlataformaRepository>();
        services.AddScoped<CaeManager.Domain.Comunicaciones.IIntencionConversacionRepository, IntencionConversacionRepository>();
        services.AddScoped<CaeManager.Application.Comunicaciones.Deteccion.IIntencionConversacionService, CaeManager.Application.Comunicaciones.Deteccion.IntencionConversacionService>();
        services.AddHttpClient<CaeManager.Application.Comunicaciones.Deteccion.IDeteccionIntencionCaeService, AnthropicDeteccionIntencionCaeService>(
                cliente => cliente.Timeout = Timeout.InfiniteTimeSpan)
            .AplicarResilienciaHttpIa(CaeManager.Infrastructure.AsistenteIa.PlazosAnthropic.IntencionCae);
        services.AddScoped<CaeManager.Domain.Comunicaciones.IRespuestaSugeridaRepository, RespuestaSugeridaRepository>();
        services.AddScoped<CaeManager.Domain.Comunicaciones.ILecturaVegaAdjuntoRepository, LecturaVegaAdjuntoRepository>();
        services.AddHttpClient<CaeManager.Application.Comunicaciones.IRedaccionRespuestaIa, AnthropicRedaccionRespuestaIaService>(
                cliente => cliente.Timeout = Timeout.InfiniteTimeSpan)
            .AplicarResilienciaHttpIa(CaeManager.Infrastructure.AsistenteIa.PlazosAnthropic.RedaccionRespuesta);
        services.AddScoped<CaeManager.Domain.Comunicaciones.IClasificacionRelevanciaCaeRepository, ClasificacionRelevanciaCaeRepository>();
        services.AddScoped<CaeManager.Domain.Gestiones.IGestionRepository, GestionRepository>();
        services.AddScoped<CaeManager.Domain.Gestiones.IGestionAutomaticaRepository, GestionAutomaticaRepository>();
        services.AddScoped<CaeManager.Domain.Integraciones.IConexionIntegracionRepository, ConexionIntegracionRepository>();
        services.AddScoped<CaeManager.Domain.Integraciones.ICredencialIntegracionRepository, CredencialIntegracionRepository>();
        services.AddScoped<CaeManager.Domain.Integraciones.ISuscripcionWebhookRepository, SuscripcionWebhookRepository>();
        services.AddScoped<CaeManager.Domain.Integraciones.IReclamacionBuzonIntegracionRepository, ReclamacionBuzonIntegracionRepository>();
        services.AddScoped<CaeManager.Domain.Integraciones.IEventoWebhookRepository, EventoWebhookRepository>();
        services.AddScoped<CaeManager.Domain.Integraciones.ISolicitudConexionMicrosoft365Repository, SolicitudConexionMicrosoft365Repository>();
        services.AddScoped<CaeManager.Domain.Integraciones.ILineaWhatsAppRepository, LineaWhatsAppRepository>();
        services.AddScoped<CaeManager.Domain.Integraciones.IProveedorPlataformaCaeRepository, ProveedorPlataformaCaeRepository>();
        services.AddScoped<CaeManager.Domain.Integraciones.IConexionPlataformaCaeRepository, ConexionPlataformaCaeRepository>();
        services.AddScoped<CaeManager.Domain.Plataforma.IOrdenMenuLateralRepository, OrdenMenuLateralRepository>();
        services.AddScoped<CaeManager.Domain.Comunicaciones.IContactoWhatsAppRepository, ContactoWhatsAppRepository>();
        services.AddScoped<CaeManager.Application.Integraciones.AccesoGraphService>();
        services.AddScoped<CaeManager.Application.Integraciones.AltaBuzonMicrosoft365Service>();
        services.AddScoped<CaeManager.Application.Integraciones.CompletarIdentidadBuzonService>();
        services.AddScoped<CaeManager.Application.Integraciones.SuscripcionAlRehabilitarService>();
        services.AddScoped<CaeManager.Application.Integraciones.RenovacionSuscripcionesWebhookService>();
        services.AddScoped<CaeManager.Application.Integraciones.ReparacionMarcaHuecoService>();
        services.AddScoped<CaeManager.Application.Integraciones.RecuperacionHuecoCorreoService>();
        services.AddSingleton<CaeManager.Application.Integraciones.ICerrojoVerificacionBuzon, CerrojoVerificacionBuzonPostgres>();
        services.AddScoped<CaeManager.Application.Integraciones.IngestaWebhookService>();
        services.AddScoped<CaeManager.Application.Integraciones.AcuseAutomaticoBuzonService>();
        services.AddScoped<CaeManager.Application.Comunicaciones.RegistroAcuseEnviado>();
        services.AddScoped<CaeManager.Application.Integraciones.IWebhookTenantResolver, WebhookTenantResolver>();
        services.AddScoped<CaeManager.Application.Integraciones.IWebhookWhatsAppTenantResolver, WebhookWhatsAppTenantResolver>();
        services.AddScoped<CaeManager.Application.Integraciones.IngestaWebhookWhatsAppService>();
        services.AddScoped<CompensacionBlobsHuerfanosIngesta.ConsultarClavesConfirmadas>(
            sp => sp.GetRequiredService<CaeManagerDbContext>().ObtenerClavesAdjuntosConfirmadosAsync);
        services.AddSingleton<CaeManager.Application.Integraciones.ISenalIngestaWhatsApp, SenalIngestaWhatsApp>();
        services.AddSingleton<CaeManager.Application.Comunicaciones.Eventos.INotificadorMensajesTiempoReal, NotificadorMensajesTiempoReal>();
        services.AddScoped<CaeManager.Domain.ApiKeys.IClaveApiRepository, ClaveApiRepository>();
        services.AddScoped<CaeManager.Domain.ApiKeys.IClaveIntegracionTenantRepository, ClaveIntegracionTenantRepository>();
        services.AddScoped<CaeManager.Domain.ApiKeys.IRastroUsoApi, RastroUsoApi>();
        services.AddScoped<CaeManager.Infrastructure.Autenticacion.EmisorTokenClaveIntegracion>();
        services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<IRestauracionCambiosDeComando>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<IDescarteCambiosPendientes>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<TransaccionDeComando>();
        services.AddScoped<ITransaccionDeComando>(sp => sp.GetRequiredService<TransaccionDeComando>());
        services.AddScoped<CaeManager.Application.Clientes.IBloqueoCarteraUsuario, BloqueoCarteraUsuario>();
        services.AddScoped<IBloqueoAccesoEfectivo, BloqueoAccesoEfectivo>();
        services.AddScoped<CaeManager.Application.Comercial.Common.IBloqueoSuscripcionStripe, BloqueoSuscripcionStripe>();
        services.AddScoped<CaeManager.Application.Tenants.IBloqueoEstadoOperativoTenant, BloqueoEstadoOperativoTenant>();
        services.AddScoped<CaeManager.Application.Cumplimiento.Subencargados.ICerrojoAltasTenantPropietario, CerrojoAltasTenantPropietario>();
        services.AddSerializacionAltasAcreditacionEmpresa();
        services.AddScoped<CaeManager.Application.Tenants.IEstadoOperativoTenant, EstadoOperativoTenant>();
        services.AddScoped<CaeManager.Infrastructure.Autenticacion.IGeneracionPoliticaExtension, GeneracionPoliticaExtension>();
        services.AddScoped<CaeManager.Application.Usuarios.IAdministradoresDelTenant, AdministradoresDelTenant>();
        services.AddScoped<CaeManager.Application.EstadoMaterializado.IEscritorEstadoMaterializado, CaeManager.Infrastructure.EstadoMaterializado.EscritorEstadoMaterializado>();
        services.AddScoped<CaeManager.Application.Empresas.IEmpresasQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Subcontratas.ISubcontratasQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Blindaje42.IBlindaje42QueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Centros.ICentrosQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Trabajadores.ITrabajadoresQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.TiposDocumento.ITiposDocumentoQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Documentos.IDocumentosQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.DocumentosIa.IDocumentosIaQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Notificaciones.INotificacionesQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Asignaciones.IAsignacionesQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Visitas.IVisitasQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Vehiculos.IVehiculosQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Configuracion.IConfiguracionQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Importacion.IImportacionQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Reportes.IReportesQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.BusquedaGlobal.IBusquedaGlobalQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Auditoria.IAuditoriaQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Tenants.ITenantsQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Facturacion.IFacturacionQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Dashboard.ICierresCuadroDireccion>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Dashboard.TarifasOperadorCae.ITarifasOperadorCaeContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Facturacion.LiquidacionesOperadorCae.ICobrosLiquidacionOperadorCaeContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Proyectos.IProyectosQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Proyectos.IRequisitosEventoQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.EstadoMaterializado.IEstadoMaterializadoQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.IContratosAccesoQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Inbound.AccesoFisico.Bitacora.IBitacoraAccesoQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Inbound.AccesoFisico.PlantillasCredencial.IPlantillaCredencialQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Domain.Inbound.AccesoFisico.IPlantillaCredencialRepository, CaeManager.Infrastructure.Inbound.Persistence.PlantillaCredencialRepository>();
        services.AddScoped<CaeManager.Application.Inbound.ConfiguracionTenant.IConfiguracionInboundQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Domain.Inbound.Configuracion.IConfiguracionInboundTenantRepository, CaeManager.Infrastructure.Inbound.Persistence.ConfiguracionInboundTenantRepository>();
        services.AddScoped<CaeManager.Domain.Inbound.Configuracion.IAvisosInboundRepository, CaeManager.Infrastructure.Inbound.Persistence.AvisosInboundRepository>();
        services.AddScoped<CaeManager.Application.Inbound.ReglasAviso.IReglasAvisoInboundRepository, CaeManager.Infrastructure.Inbound.Persistence.ReglasAvisoInboundRepository>();
        services.AddScoped<CaeManager.Domain.Inbound.Requisitos.IEquivalenciaDocumentalRepository, CaeManager.Infrastructure.Inbound.Persistence.EquivalenciaDocumentalRepository>();
        services.AddScoped<CaeManager.Application.Empresas.IUsoCifEmpresaContratista, CaeManager.Infrastructure.Inbound.Persistence.UsoCifEmpresaContratistaEnBase>();
        services.AddScoped<CaeManager.Application.Inbound.AutorizacionesLectura.IAutorizacionesLecturaQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Inbound.ConsentimientoLectura.IConsentimientoLecturaQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Retencion.IRetencionQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Incidencias.IIncidenciasQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Comunicaciones.IComunicacionesQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.AsistenteIa.Tareas.ITareasAsistenteQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Telemetria.ITelemetriaQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.ApiKeys.IApiKeysQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Integraciones.IIntegracionesQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Gestiones.IGestionesQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Integraciones.IProveedoresPlataformaCaeQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Plantillas.IPlantillasQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        // Cota de lectura de una revocación hecha desde otro circuito; ver CaducidadAlcanceOptions.
        services.Configure<CaducidadAlcanceOptions>(opciones => opciones.Caducidad = CaducidadAlcanceOptions.DesdeSegundos(
            configuration.GetValue(CaducidadAlcanceOptions.ClaveConfiguracion, CaducidadAlcanceOptions.MaximoSegundos)));
        services.AddScoped<AlcanceDatosService>();
        // El criterio de Outbound memoiza «¿es solo Inbound?» con la misma caducidad que el alcance (BAJA 4 de la PR #2379).
        // Sustituye el registro de Application; ICriterioDeOutbound e IMemoPorContexto ya apuntan a esta instancia.
        services.AddScoped(sp => new CaeManager.Application.Common.CriterioDeOutbound(sp,
            CaducidadAlcanceOptions.Acotar(sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<CaducidadAlcanceOptions>>().Value.Caducidad)));
        services.AddScoped<IAlcanceDatosService>(sp => sp.GetRequiredService<AlcanceDatosService>());
        // La MISMA instancia que memoiza: invalidar otra sería no invalidar nada.
        services.AddScoped<IInvalidadorAlcance>(sp => sp.GetRequiredService<AlcanceDatosService>());
        // Eje distinto del anterior a proposito: alcance de LECTURA frente a
        // autoridad para MODIFICAR. Ver IAutoridadAsignacionesService.
        services.AddScoped<IAutoridadAsignacionesService, AutoridadAsignacionesService>();
        services.AddScoped<CaeManager.Application.Operaciones.IOperacionesQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Tenants.IEncargosAdministracionQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Plataforma.IPlataformaQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Plataforma.IConcesionesAprovisionamientoQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        // Revalida contra la base la sesión privilegiada que el token nombre —
        // sesión abierta y en ventana, concesión vigente, tenant en alcance —
        // y la memoiza por petición. Scoped y no singleton porque su respuesta
        // depende de la sesión: es del alcance del usuario, no del proceso.
        services.AddScoped<CaeManager.Application.Plataforma.ISesionPrivilegiadaActual,
            CaeManager.Infrastructure.Plataforma.SesionPrivilegiadaActual>();
        services.AddScoped<CaeManager.Application.Plataforma.ICoordenadaSesionPrivilegiada,
            CaeManager.Infrastructure.Plataforma.SesionPrivilegiadaActual>();
        // PD-A3: abre el ámbito de elevación y, con él, mueve el rol Postgres
        // de la conexión de este ámbito de DI entre cae_app_soporte y
        // cae_app_aprovisionamiento. Scoped: depende de la conexión de ESTE
        // CaeManagerDbContext, no del proceso.
        services.AddScoped<CaeManager.Application.Plataforma.IElevacionEscrituraPrivilegiada,
            CaeManager.Infrastructure.Plataforma.ElevacionEscrituraPrivilegiada>();
        // Raíz de confianza de bootstrap, y nada más: crear la PRIMERA
        // concesión, cuando todavía no hay ninguna de la que derivar autoridad.
        // Abrir una sesión ya no pasa por aquí — lo autoriza la concesión.
        //
        // Desde A2 la raíz es una PERSONA designada por el despliegue, no el
        // tenant de plataforma: ese tenant es también el operativo de la empresa,
        // así que cualquiera de sus miembros podía acuñarse autoridad.
        // Autoridad para EJERCER AdminPlataforma, distinta de la de adquirirla.
        // Dos preguntas separadas —sobre un tenant y globalmente— para que el
        // llamante declare qué alcance necesita en vez de recibir el más amplio
        // por omisión.
        services.AddScoped<CaeManager.Application.Plataforma.IAutorizacionAdminPlataforma,
            CaeManager.Infrastructure.Plataforma.AutorizacionAdminPlataformaPorConcesion>();

        // Matriz de auto-concesión: qué capacidad puede darse cada quien a sí
        // mismo. La raíz solo interviene en el acto fundacional; después, quien
        // tiene AdminPlataforma vigente puede darse SoporteLectura.
        services.AddScoped<CaeManager.Application.Plataforma.IAutorizacionAutoConcesion,
            CaeManager.Infrastructure.Plataforma.AutorizacionAutoConcesionPorMatriz>();
        services.AddScoped<CaeManager.Application.Plataforma.IRaizBootstrapPlataforma,
            CaeManager.Infrastructure.Plataforma.RaizBootstrapPorIdentidadDesignada>();
        services.AddScoped<CaeManager.Application.Plataforma.IPlataformaWriter,
            CaeManager.Infrastructure.Plataforma.PlataformaWriter>();
        // Escribe en el mismo DbContext scoped que el comando que lo invoca:
        // así la doble escritura entra en el SaveChanges del comando y es
        // transaccional sin transacción explícita (F1 del plan de migración).
        services.AddScoped<CaeManager.Application.Operaciones.IAsignacionesOperativasWriter,
            CaeManager.Infrastructure.Operaciones.AsignacionesOperativasWriter>();
        // Mismo DbContext scoped y mismo motivo: la cartera, la fila heredada y
        // la solicitud aceptada entran en un único SaveChanges.
        services.AddScoped<CaeManager.Application.Operaciones.ICatalogoIncorporacionCartera,
            CaeManager.Infrastructure.Operaciones.CatalogoIncorporacionCartera>();
        // Responsabilidad Inbound (Q25): la Asignación de Cartera Inbound, que no autoriza. Mismo DbContext scoped:
        // la desactivación de un Gestor CAE la cierra en la misma transacción que su cartera Outbound.
        services.AddScoped<CaeManager.Application.Operaciones.ICoberturaGestionInbound,
            CaeManager.Infrastructure.Operaciones.ResponsabilidadInbound>();
        services.AddScoped<CaeManager.Application.Operaciones.IResponsabilidadInbound,
            CaeManager.Infrastructure.Operaciones.ResponsabilidadInbound>();
        services.AddSingleton<ISanitizadorHtmlService, GanssSanitizadorHtmlService>();
        // Sin estado propio (abre una conexión Npgsql nueva por llamada) — una sola instancia sirve.
        services.AddSingleton<IEleccionLiderService, EleccionLiderPostgresService>();
        // Horizonte 2.4: sin estado propio (delega en el Hub global de
        // Sentry ya inicializado por Program.cs), así que un singleton es
        // suficiente y evita crear una instancia por request.
        services.AddSingleton<IAlertaOperativa, SentryAlertaOperativa>();
        // La clase concreta se registra además de la interfaz: las páginas de
        // administración necesitan sus listados, y los Commands solo la
        // comprobación de IDirectorioUsuariosService.
        services.AddScoped<DirectorioUsuariosTenant>();
        services.AddScoped<CaeManager.Infrastructure.Autorizacion.ILecturaPersonasDelegadas, CaeManager.Infrastructure.Autorizacion.LecturaPersonasDelegadas>();
        services.AddScoped<IDirectorioUsuariosService>(sp => sp.GetRequiredService<DirectorioUsuariosTenant>());
        services.AddScoped<CaeManager.Application.Clientes.IDirectorioDestinosCartera>(sp => sp.GetRequiredService<DirectorioUsuariosTenant>());
        services.AddScoped<CaeManager.Application.Usuarios.IDirectorioEquipoCoordinador>(sp => sp.GetRequiredService<DirectorioUsuariosTenant>());
        services.AddScoped<CaeManager.Application.Comunicaciones.Queries.ObtenerCompanerosGestorCae.IDirectorioCompanerosGestorCae>(sp => sp.GetRequiredService<DirectorioUsuariosTenant>());
        services.AddScoped<CaeManager.Application.Cumplimiento.AceptacionContractual.ICorreoDeCuentaAceptante>(sp => sp.GetRequiredService<DirectorioUsuariosTenant>());
        services.AddScoped<CaeManager.Application.Usuarios.ISegundoFactorDeCuentas, SegundoFactorDeCuentasIdentity>();
        services.AddScoped<CaeManager.Application.Plataforma.IConcesionAdministradorPorPlataforma,
            CaeManager.Infrastructure.Plataforma.ConcesionAdministradorPorPlataforma>();
        services.AddScoped<CaeManager.Application.Plataforma.IAjusteSegundoFactorPorPlataforma,
            CaeManager.Infrastructure.Plataforma.AjusteSegundoFactorPorPlataforma>();
        services.AddScoped<CaeManager.Application.Plataforma.IRevocacionOperadorCaeExternoPorSoporte,
            CaeManager.Infrastructure.Plataforma.RevocacionOperadorCaeExternoPorSoporte>();
        services.AddScoped<CaeManager.Application.ContactosSeguridad.IContactosSeguridadPlataforma,
            CaeManager.Infrastructure.Plataforma.ContactosSeguridadPlataforma>();
        services.AddScoped<CaeManager.Application.Seguridad.Incidentes.Aviso.IIncidentesSeguridadPlataforma,
            CaeManager.Infrastructure.Plataforma.IncidentesSeguridadPlataforma>();
        services.AddScoped<CaeManager.Application.Usuarios.IAvatarDeCuentas, AvatarDeCuentasIdentity>();
        services.AddScoped<CaeManager.Application.Usuarios.Queries.ObtenerNombreCuenta.ILectorNombreCuenta, LectorNombreCuentaIdentity>();
        // P1-I2: las escrituras de cuentas de Identity pasan por Commands de
        // Application; este es su único camino hasta UserManager fuera del login.
        services.AddScoped<CaeManager.Application.Usuarios.IGestionCuentasUsuario, GestionCuentasUsuarioIdentity>();
        // Autoridad para vincular tenants: Administrador DEL CLIENTE DELEGANTE
        // (ADR-004 § 12.2). No consulta EsPlataforma a propósito — Hydra nunca
        // inicia una delegación (§ 11.1).
        services.AddScoped<CaeManager.Application.Tenants.IAutorizacionDelegacionTenant,
            AutorizacionDelegacionPorAdministradorDelCliente>();
        // Administrador del Tenant propietario, leído en base: el predicado que usa la autorización
        // de arriba. Logo del Tenant: ese Administrador o Soporte TALVEG con Aprovisionamiento sobre
        // ese Tenant (contrato del selector de Tenant, I7).
        services.AddScoped<CaeManager.Application.Tenants.IAdministradorDelTenantPropietario,
            AdministradorDelTenantPropietarioEnBase>();
        // Encargo pleno (2026-10-15): si el Tenant propietario tiene Administrador propio que pueda actuar.
        services.AddScoped<CaeManager.Application.Tenants.ITenantConAdministradorPropio, TenantConAdministradorPropioEnBase>();
        services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound.ILectorDocumentosInbound, LectorDocumentosInboundEnBase>();
        HashSet<Guid> LeerTenantsSombra() => configuration.GetSection("Inbound:Validacion:TenantsSombra").GetChildren()
            .Select(c => Guid.TryParse(c.Value, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty).ToHashSet();
        var colaInicio = new CaeManager.Application.Inbound.ContratosAcceso.Informes.DisponibilidadColaInicioInbound(
            () => configuration[CaeManager.Application.Inbound.ContratosAcceso.Informes.DisponibilidadColaInicioInbound.Clave]);
        services.AddSingleton(colaInicio);
        if (colaInicio.Habilitada && LeerTenantsSombra().Count > 0)
        {
            services.AddSingleton(new CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.TenantsSombraInbound(
                () => colaInicio.Habilitada ? LeerTenantsSombra() : new HashSet<Guid>()));
            services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.IRegistroSombraInbound, RegistroSombraInbound>();
            services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.IInformeSombraInbound, InformeSombraInbound>();
            services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.CapturaSombraInbound>();
        }
        services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.ISerializacionFechasDocumentoOriginal,
            SerializacionFechasDocumentoOriginal>();
        services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.IProteccionLoteInbound,
            ProteccionLoteInbound>();
        // Señal sin datos X-3 (B-12): app_inbound_senalar, la emite el Tenant TEC tras subir un Documento o declarar un perfil.
        services.AddScoped<CaeManager.Application.Inbound.Senales.ISenalizadorInbound, CaeManager.Infrastructure.Inbound.Senales.SenalizadorInboundEnBase>();
        services.AgregarSuscriptor<CaeManager.Infrastructure.Inbound.Senales.SuscriptorSenalesInbound>();
        // Cotejo de CIF del alta de una Empresa contratista (B-07b): app_inbound_empresa_por_cif, fuera de transacción.
        services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.Queries.CotejarCifEmpresaContratista.ICotejoCifInbound, CotejoCifInboundEnBase>();
        // Vínculo del contrato de acceso con el Tenant TEC por CIF (DN-1 (b)): app_inbound_vincular_contrato_por_cif, con transacción propia.
        services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista.IVinculoContratoPorCif, VinculoContratoPorCifEnBase>();
        // Asignaciones confirmables, PR 2: el Tenant TCE confirma o rechaza una asignación por app_inbound_tce_decidir_asignacion (DEFINER).
        services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador.IDecisorAsignacionTrabajadorTce, DecisorAsignacionTrabajadorTceEnBase>();
        services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.Queries.ContarAsignacionesPendientes.IContadorAsignacionesPendientesTce, ContadorAsignacionesPendientesTceEnBase>();
        services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso.RecuentoAsignacionesPagina>();
        // Asignaciones confirmables: el Tenant TCE lee las asignaciones de su contrato por app_inbound_reservar_lectura y
        // app_inbound_tce_asignaciones_del_contrato_v2 (DEFINER, VOLATILE; traza confirmada antes de entregar datos).
        services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso.ILectorAsignacionesContratoTce, LectorAsignacionesContratoTceEnBase>();
        // Trabajadores de las Empresas contratistas, paso 5: el Tenant TCE los da de alta, los corrige y los asigna, y lee los que puede
        // corregir, por app_inbound_tce_alta_trabajador, _corregir_trabajador y _trabajadores_del_contrato (DEFINER). Apagado salvo
        // DisponibilidadEscrituraTrabajadoresContratistas.
        services.AddScoped<CaeManager.Application.Inbound.TrabajadoresContratistas.Commands.IEscritorTrabajadoresContratistas, EscritorTrabajadoresContratistasEnBase>();
        services.AddScoped<CaeManager.Application.Inbound.TrabajadoresContratistas.Queries.ObtenerTrabajadoresContratistas.ILectorTrabajadoresContratistas, LectorTrabajadoresContratistasEnBase>();
        // Elegibilidad del Tenant TEC de la referencia del atajo (DN-1 (a)): app_inbound_tenant_tec_elegible_para_contrato, solo un booleano.
        services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista.ITenantTecDeReferenciaElegible, TenantTecDeReferenciaElegibleEnBase>();
        // Bloqueo del atajo (DECISION_LOG 2026-12-06): FOR SHARE de la Empresa contratista frente al FOR UPDATE del cambio de CIF.
        services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista.IBloqueoEmpresaContratistaDelAtajo, CaeManager.Infrastructure.Inbound.Persistence.BloqueoEmpresaContratistaDelAtajoEnBase>();
        // Lectura inversa X-2 (demo Inbound, P1): los requisitos que los Tenants TCE piden al Tenant TEC del contexto firmado.
        services.AddScoped<CaeManager.Infrastructure.Inbound.FileStorage.AdaptadorAlmacenOriginalesInbound>();
        services.AddScoped<CaeManager.Application.Inbound.FormulariosCentro.ILectorArchivoFormularioCentroTec, LectorArchivoFormularioCentroTecEnBase>();
        services.AddScoped<CaeManager.Application.Inbound.FormulariosCentro.ICompositorFormularioCentroPdf,
            CaeManager.Infrastructure.Inbound.FormulariosCentro.CompositorFormularioCentroEnProcesoAparte>();
        services.AddScoped<CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec.ILectorFormulariosCentroTec, LectorFormulariosCentroTecEnBase>();
        services.AddScoped<CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec.ReferenciasCorreccionTec>();
        services.AddScoped<CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec.ILectorRequerimientosTec, LectorRequerimientosTecEnBase>();
        services.AddScoped<CaeManager.Domain.Inbound.EvidenciasInbound.IEvidenciaInboundRepository, EvidenciaInboundRepository>();
        services.AddScoped<CaeManager.Domain.Inbound.EvidenciasInbound.IVeredictoInboundRepository, VeredictoInboundRepository>();
        services.AddScoped<CaeManager.Domain.Inbound.EvidenciasInbound.IRevalidacionInboundRepository, RevalidacionInboundRepository>();
        services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.IVeredictosInboundQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Domain.Inbound.AccesoFisico.ICredencialAccesoRepository, CredencialAccesoRepository>();
        services.AddScoped<CaeManager.Domain.Inbound.AccesoFisico.IRegistroAccesoRepository, RegistroAccesoRepository>();
        // Solo la lectura, para la comprobación de la portería (O6: comprobar no escribe nada).
        services.AddScoped<CaeManager.Domain.Inbound.AccesoFisico.ILectorUltimoRegistroAcceso>(
            sp => sp.GetRequiredService<CaeManager.Domain.Inbound.AccesoFisico.IRegistroAccesoRepository>());
        services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.IDisponibilidadDevolucionCertificado>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.IEvidenciasInboundQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.PendientesValidacion.IPendientesValidacionInboundQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        // ADR-013, mecanismo 10: Inbound nombra en la consulta de accesos del Núcleo las copias que registra con el Id de su evidencia.
        services.AddScoped<CaeManager.Application.Auditoria.IContribucionTitulosDocumentoSensible,
            CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.TitulosEvidenciasInbound>();
        // ADR-013, mecanismo 10: al restaurar un Trabajador, Inbound impide que supere el límite de un contrato de acceso.
        services.AddScoped<CaeManager.Application.Trabajadores.IReglaAlRestaurarTrabajador,
            CaeManager.Application.Inbound.ConsentimientoLectura.PlazasAlRestaurarTrabajador>();
        // ADR-013, mecanismo 10 (K-17): Outbound e Inbound aportan sus claves de archivo a los barridos del Núcleo. La declaración de
        // módulos hace que la reparación de adjuntos falle cerrada si a uno le falta su contribución.
        services.AddSingleton(new CaeManager.Infrastructure.FileStorage.ModulosConReferenciasArchivo(
            [CaeManager.Infrastructure.Outbound.FileStorage.ReferenciasArchivoOutbound.NombreDelModulo,
                CaeManager.Infrastructure.Inbound.FileStorage.ReferenciasArchivoInbound.NombreDelModulo]));
        services.AddSingleton<CaeManager.Infrastructure.FileStorage.IContribucionReferenciasArchivo,
            CaeManager.Infrastructure.Outbound.FileStorage.ReferenciasArchivoOutbound>();
        services.AddSingleton<CaeManager.Infrastructure.FileStorage.IContribucionReferenciasArchivo,
            CaeManager.Infrastructure.Inbound.FileStorage.ReferenciasArchivoInbound>();
        // Archivos apuntados que nadie referencia (#2123): solo cuenta, y apagado de serie.
        services.Configure<RecuentoArchivosSinDuenoOptions>(
            configuration.GetSection(RecuentoArchivosSinDuenoOptions.SeccionConfiguracion));
        services.AddScoped<RecuentoArchivosSinDueno>();
        services.AddHostedService<RecuentoArchivosSinDuenoHostedService>();
        // Lectura inversa X-2 (demo Inbound, P0b): el veredicto de los Tenants TCE sobre los Documentos del Tenant TEC del
        // contexto firmado (LecturaVeredictosTecPorAsignacion). Lo consume ObtenerRequerimientosTecQuery.
        services.AddScoped<CaeManager.Application.Inbound.AutorizacionesLectura.ILectorVeredictosTec, LectorVeredictosTecEnBase>();
        // Carné del Trabajador (AF-04): las credenciales que los Tenants TCE emitieron a los Trabajadores del Tenant TEC del
        // contexto firmado. Lo pide ObtenerCarnesTecQuery.
        services.AddScoped<CaeManager.Application.Inbound.CredencialesAcceso.ILectorCredencialesTec, LectorCredencialesTecEnBase>();
        // B-09b: los contratos de acceso vinculados con el Tenant TEC, por app_inbound_tec_contratos_vinculados() (DEFINER).
        services.AddScoped<CaeManager.Application.Inbound.ConsentimientoLectura.ILectorContratosVinculadosTec, LectorContratosVinculadosTecEnBase>();
        // Bloqueo de las asignaciones del Tenant TEC (revisión Codex de la PR #483): FOR SHARE de los Trabajadores frente a su baja.
        services.AddScoped<CaeManager.Application.Inbound.ConsentimientoLectura.IBloqueoTrabajadoresAsignables, CaeManager.Infrastructure.Inbound.Persistence.BloqueoTrabajadoresAsignablesEnBase>();
        // Subida del Tenant TEC a un requerimiento (revisión Codex de la PR #568): FOR SHARE de la asignación frente a su retirada o rechazo.
        services.AddScoped<CaeManager.Application.Inbound.ConsentimientoLectura.IBloqueoAsignacionTrabajadorContrato, CaeManager.Infrastructure.Inbound.Persistence.BloqueoAsignacionTrabajadorContratoEnBase>();
        // B-09b, PR 2: aceptar o rechazar un contrato de acceso Pendiente de confirmar, por app_inbound_tec_decidir_contrato (DEFINER).
        services.AddScoped<CaeManager.Application.Inbound.ConsentimientoLectura.IDecisorContratoAccesoTec, DecisorContratoAccesoTecEnBase>();
        // Mis ingresos (AF-15): las entradas y salidas que los Tenants TCE registraron de los Trabajadores del Tenant TEC del
        // contexto firmado. Lo pide ObtenerIngresosTecQuery.
        services.AddScoped<CaeManager.Application.Inbound.AccesoFisico.IngresosTec.ILectorIngresosTec, LectorIngresosTecEnBase>();
        // B-29: Información del Centro. El Tenant TCE la escribe y la lee en su propio Tenant; el Tenant TEC la lista, la
        // descarga y la acusa por las funciones definer app_inbound_tec_*informacion_centro.
        services.AddScoped<CaeManager.Application.Inbound.InformacionCentro.ICuestionariosInduccionCentro, CuestionariosInduccionCentro>();
        services.AddScoped<CaeManager.Domain.Inbound.InformacionCentro.IDocumentoInformacionCentroRepository, DocumentoInformacionCentroRepository>();
        services.AddScoped<CaeManager.Application.Inbound.FormulariosCentro.IDevolucionesFormularioCentroTec, DevolucionesFormularioCentroTec>();
        services.AddScoped<CaeManager.Application.Inbound.FormulariosCentro.IGeneracionesFormularioCentroTec, GeneracionesFormularioCentroTec>();
        services.AddScoped<CaeManager.Application.Inbound.AccesoFisico.Presentes.ILectorPlanificacionCentro, PlanificacionCentro>();
        services.AgregarAvisosSucesoInbound();
        services.AddScoped<CaeManager.Application.Inbound.AccesoFisico.Presentes.ISucesosPreventivosCentro, SucesosPreventivosCentro>();
        services.AddScoped<CaeManager.Application.Inbound.AccesoFisico.Presentes.ILectorSucesosCentro, SucesosPreventivosCentro>();
        services.AddScoped<CaeManager.Application.Inbound.AccesoFisico.Presentes.IPlanificacionCentro, PlanificacionCentro>();
        services.AddScoped<CaeManager.Application.Inbound.AccesoFisico.Presentes.IMatricesConcurrenciaCentro, MatricesConcurrenciaCentro>();
        services.AddScoped<CaeManager.Application.Inbound.AccesoFisico.Presentes.ILectorMatrizConcurrencia>(
            sp => sp.GetRequiredService<CaeManager.Application.Inbound.AccesoFisico.Presentes.IMatricesConcurrenciaCentro>());
        services.AddScoped<CaeManager.Application.Inbound.FormulariosCentro.IPublicacionesFormularioCentro, PublicacionesFormularioCentro>();
        services.AddScoped<CaeManager.Application.Inbound.ConfiguracionCentro.ILectorPreparacionCentro, LectorPreparacionCentro>();
        services.AddScoped<CaeManager.Application.Inbound.InformacionCentro.IInformacionCentroQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        services.AddScoped<CaeManager.Application.Inbound.InformacionCentro.ILectorInformacionCentroTec, LectorInformacionCentroTecEnBase>();
        services.AddScoped<CaeManager.Application.Tenants.Logo.IAutorizacionLogoTenant,
            CaeManager.Application.Tenants.Logo.AutorizacionLogoTenant>();
        // Encargo de administración (D-8): el perfil de Propiedad de la cuenta en su Tenant de
        // origen, leído de Identity. Su único consumidor es TechoDeRolPorEncargo (trinquete
        // RolDeOrigenFueraDeAutorizacionTests).
        services.AddScoped<CaeManager.Application.Tenants.IPerfilDePropiedadEnOrigen,
            PerfilDePropiedadEnOrigenEnBase>();
        // Deuda (decisión Chris 2026-10-20): el rol efectivo en un Tenant beneficiario delegado es
        // el perfil de origen, sin encargo, y CurrentUserService ya no resuelve este techo. Se
        // registra mientras el Encargo de administración exista y lo usen sus pruebas.
        // Aquí y no en AddApplication porque depende del puerto de arriba y de los contextos
        // de consulta: un contenedor que solo componga Application no lo necesita.
        services.AddScoped<CaeManager.Application.Tenants.TechoDeRolPorEncargo>();
        // Quién registra, retira y lee el encargo: nunca el rol efectivo (ver la clase).
        services.AddScoped<CaeManager.Application.Tenants.Encargo.AutoridadSobreElEncargo>();

        var almacenamiento = configuration.GetSection(DiskFileStorageServiceOptions.SeccionConfiguracion);
        services.Configure<DiskFileStorageServiceOptions>(almacenamiento);
        // El disco exige el análisis siempre que reciba un motor, incluso sin la bandera.
        if (almacenamiento.GetValue<bool>(nameof(DiskFileStorageServiceOptions.ExigirAntivirus)))
            services.AddSingleton<CaeManager.Application.Common.Archivos.IAnalizadorAntivirusLocal>(
                new AnalizadorAntivirusClamd(almacenamiento.GetSection("Clamd")));

        // Seguimiento de S-C-3 (ASVS 4.0.3 V12.1.1): un único presupuesto por proceso de
        // los bytes de documento cargados en memoria, compartido por el almacenamiento y
        // por la Subida múltiple. Singleton porque cuenta el proceso entero; un valor
        // fuera de rango impide arrancar (ver OpcionesPresupuestoMemoriaDocumentos).
        services.AddOptions<OpcionesPresupuestoMemoriaDocumentos>()
            .Bind(configuration.GetSection(OpcionesPresupuestoMemoriaDocumentos.SeccionConfiguracion))
            .Validate(o => o.SonValidas(),
                $"{OpcionesPresupuestoMemoriaDocumentos.SeccionConfiguracion}: MaximoBytes tiene que ser al menos " +
                $"{OpcionesPresupuestoMemoriaDocumentos.MinimoBytes} y EsperaMaxima, mayor que cero y de cinco minutos como mucho.")
            .ValidateOnStart();
        services.AddSingleton(sp => new PresupuestoMemoriaDocumentos(
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<OpcionesPresupuestoMemoriaDocumentos>>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddSingleton<IPresupuestoMemoriaDocumentos>(sp => sp.GetRequiredService<PresupuestoMemoriaDocumentos>());

        // Único backend de almacenamiento de Documentos: disco local.
        //
        // El backend de S3 se retiró (auditoría del Módulo 2). Existía para
        // desbloquear multi-réplica, y eso no está en juego: producción no tiene
        // réplicas, y la durabilidad ya la cubre el respaldo Borg de
        // /data/documentos contra el Storage Box. Desde P1-F2 hay, eso sí, dos
        // ranuras (caemanager-app-azul/-verde) sobre el MISMO volumen: durante
        // el drenaje de un relevo la versión anterior sigue sirviendo sus
        // circuitos junto a la nueva, así que un cambio del formato en disco
        // tiene que poder leerlo y escribirlo también la versión anterior.
        //
        // A cambio traía riesgo real: no cifraba el contenido —quedó fuera del
        // cifrado en reposo y del formato versionado por tenant que sí tiene el
        // disco—, no tenía ni una prueba frente a las once del backend de disco
        // (aislamiento entre tenants y manipulación incluidos), y usaba
        // credenciales estáticas compartidas por todos los tenants. Bastaba una
        // variable de entorno para cambiar el almacén a esas condiciones sin que
        // nada avisara.
        //
        // Si algún día hace falta almacenamiento compartido, el sustituto debe
        // nacer con el formato v2 de DiskFileStorageService, no retrofitado.
        //
        // Scoped, no Singleton: depende de ITenantActual, que es scoped — ver
        // Project-Hydra-Negocio/tecnico/docs/MULTITENANCY.md § 4.6.
        services.AddScoped<DiskFileStorageService>();
        services.AddScoped<IFileStorageService>(sp => sp.GetRequiredService<DiskFileStorageService>());
        services.AddScoped<CaeManager.Application.Common.Archivos.IRegistroArchivosPendientes,
            CaeManager.Infrastructure.Persistence.Repositories.RegistroArchivosPendientes>();
        // La lectura que cruza Tenants, con la carpeta y la clave del Tenant propietario indicado. Va en una instancia
        // distinta de la de IFileStorageService (DiskFileStorageService no implementa el puerto y su método es internal),
        // para que un consumidor del almacenamiento del Tenant activo no la alcance con un cast. Solo la consume el
        // adaptador de Inbound de abajo (AlmacenDeDiscoSoloPorSusPuertosTests).
        services.AddScoped<CaeManager.Application.Common.Archivos.IAlmacenArchivosDelTenantPropietario, LecturaDeDiscoDelTenantPropietario>();
        // Inbound M1, PR 4: lectura del original de la Empresa contratista desde el Tenant del Cliente empresarial. Desde
        // ADR-013 M2 (K-3) la implementa un adaptador del módulo Inbound sobre el almacén del Núcleo, no el almacén de
        // disco; solo la consumen los handlers que deciden antes la autoridad (ConsumidoresDelLectorInboundAcotadosTests).
        services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.IAlmacenOriginalesInbound,
            CaeManager.Infrastructure.Inbound.FileStorage.AdaptadorAlmacenOriginalesInbound>();
        // B-29 (opción (a) de Chris, «Puerta revisada (a)»): el mismo adaptador abre el PDF de la Información del Centro
        // del Tenant TCE para el Tenant TEC, solo con el DTO de la función definer. Solo lo consume
        // DescargarInformacionCentroTecQueryHandler (ConsumidoresDeLaInformacionCentroTecTests).
        services.AddScoped<CaeManager.Application.Inbound.InformacionCentro.IAlmacenInformacionCentroInbound,
            CaeManager.Infrastructure.Inbound.FileStorage.AdaptadorAlmacenOriginalesInbound>();

        // El despliegue real vive en un .env que no está en el repositorio, así
        // que desde aquí no se puede descartar que alguno siga declarando la
        // opción retirada. Un despliegue que crea estar guardando en S3 y en
        // realidad guarde en disco es peor que uno que lo sepa: mismo criterio
        // ruidoso que tenía el aviso anterior.
        if (configuration.GetValue<bool>("AlmacenamientoS3:Activo"))
        {
            Console.WriteLine(
                "[AVISO] AlmacenamientoS3:Activo sigue definido en la configuración, pero ese backend " +
                "se retiró: los documentos se guardan en disco local. Retira la variable del despliegue.");
        }

        services.Configure<LibreOfficeConversorWordPdfServiceOptions>(configuration.GetSection(LibreOfficeConversorWordPdfServiceOptions.SeccionConfiguracion));
        services.AddSingleton<IConversorWordPdfService, LibreOfficeConversorWordPdfService>();
        services.AddHostedService<LimpiezaTemporalesConversionWordHostedService>();

        // Política de retención RGPD: los plazos son decisión legal y viven en
        // configuración, no en el código (ver RetencionDatosOptions).
        services.Configure<RetencionDatosOptions>(
            configuration.GetSection(RetencionDatosOptions.SeccionConfiguracion));

        // Alta autónoma (DA-10): apagada por defecto en todos los entornos (ver AltaAutonomaOptions).
        services.Configure<CaeManager.Application.AltaAutonoma.AltaAutonomaOptions>(
            configuration.GetSection(CaeManager.Application.AltaAutonoma.AltaAutonomaOptions.SeccionConfiguracion));
        // Registro y verificación del correo (A3): SolicitudesAlta sigue cerrada y se llega a ella por funciones
        // SECURITY DEFINER acotadas. El remitente depende del entorno y lo registra la capa Web.
        services.AddScoped<CaeManager.Application.AltaAutonoma.IAccesoSolicitudesAlta, AltaAutonoma.AccesoSolicitudesAlta>();
        services.AddScoped<CaeManager.Application.AltaAutonoma.IExistenciaCuentaPorCorreo, AltaAutonoma.ExistenciaCuentaPorCorreo>();
        services.AddScoped<CaeManager.Application.AltaAutonoma.ServicioRegistroAlta>();
        services.AddScoped<CaeManager.Application.AltaAutonoma.ServicioDatosOrganizacionAlta>();
        services.AddScoped<CaeManager.Application.AltaAutonoma.IPreparacionContrasenaAlta, AltaAutonoma.PreparacionContrasenaAlta>();
        // Caducidad y borrado de datos de las Solicitudes de alta (A8, DA-7): servicio de fondo con elección de líder.
        services.Configure<CaeManager.Application.AltaAutonoma.LimpiezaSolicitudesAltaOptions>(
            configuration.GetSection(CaeManager.Application.AltaAutonoma.LimpiezaSolicitudesAltaOptions.SeccionConfiguracion));
        services.AddScoped<CaeManager.Application.AltaAutonoma.ILimpiezaSolicitudesAlta, AltaAutonoma.LimpiezaSolicitudesAlta>();
        services.AddScoped<CaeManager.Application.AltaAutonoma.ServicioLimpiezaSolicitudesAlta>();
        services.AddHostedService<AltaAutonoma.LimpiezaSolicitudesAltaHostedService>();

        // Kill switch de la detección previa a clasificación de Documento
        // (ver DeteccionPreviaDocumentoOptions) — apagado por defecto hasta
        // que exista DPA de subencargado para datos de salud (P0-4 de
        // Project-Hydra-Negocio/MATURITY_REVIEW.md).
        services.Configure<DeteccionPreviaDocumentoOptions>(
            configuration.GetSection(DeteccionPreviaDocumentoOptions.SeccionConfiguracion));

        // Mismo criterio que el kill switch de arriba, para el flujo
        // "Actualizar documentación desde conversación" (ver
        // ExtraccionDocumentoAdjuntoOptions) — decisión del usuario, 2026-08-08.
        services.Configure<ExtraccionDocumentoAdjuntoOptions>(
            configuration.GetSection(ExtraccionDocumentoAdjuntoOptions.SeccionConfiguracion));

        // Interruptor propio de la lectura por Vega en segundo plano (DN-K, D1 (a), 2026-11-22): apagado por defecto y
        // exigido además de la puerta de arriba, que comparte con F-05 (ver LecturaVegaAdjuntoOptions).
        services.Configure<LecturaVegaAdjuntoOptions>(
            configuration.GetSection(LecturaVegaAdjuntoOptions.SeccionConfiguracion));

        // Cola durable en PostgreSQL (P2 #22 de Project-Hydra-Negocio/MATURITY_REVIEW.md
        // — antes, Channel<T> en memoria: un reinicio del proceso perdía los
        // encargos pendientes sin dejar rastro). Scoped como cualquier otro
        // repositorio: el hosted service abre su propio scope de DI por
        // tenant/ciclo de sondeo, igual que ya hacía con la cola en memoria.
        services.AddScoped<ITrabajoAnalisisDocumentoRepository, TrabajoAnalisisDocumentoRepository>();
        services.AddScoped<CaeManager.Application.Documentos.Verificacion.ITransaccionDocumentoBloqueado, TransaccionDocumentoBloqueado>();
        services.AddHostedService<ProcesadorAnalisisDocumentoHostedService>();

        // Exportación completa en autoservicio del Tenant propietario (#2008, D-8): la solicitud, su candado por
        // Tenant, la contraseña protegida con Data Protection, el almacén de zips y la cola durable que los genera
        // bajo la RLS de cada Tenant, con el patrón de la cola de análisis de arriba.
        services.Configure<CaeManager.Infrastructure.Exportacion.OpcionesAlmacenExportacionesCompletas>(
            configuration.GetSection(CaeManager.Infrastructure.Exportacion.OpcionesAlmacenExportacionesCompletas.SeccionConfiguracion));
        services.AddScoped<CaeManager.Domain.Exportacion.ISolicitudExportacionCompletaRepository, SolicitudExportacionCompletaRepository>();
        services.AddScoped<CaeManager.Application.Exportacion.ICandadoExportacionCompleta, CaeManager.Infrastructure.Exportacion.CandadoExportacionCompleta>();
        services.AddSingleton<CaeManager.Application.Exportacion.IProtectorContrasenaExportacion, CaeManager.Infrastructure.Exportacion.ProtectorContrasenaExportacion>();
        services.AddSingleton<CaeManager.Infrastructure.Exportacion.AlmacenExportacionesCompletasEnDisco>();
        services.AddSingleton<CaeManager.Application.Exportacion.IAlmacenExportacionesCompletas>(
            sp => sp.GetRequiredService<CaeManager.Infrastructure.Exportacion.AlmacenExportacionesCompletasEnDisco>());
        services.AddHostedService<CaeManager.Infrastructure.Exportacion.GeneradorExportacionCompletaHostedService>();

        // Firma ECDSA P-256 de la credencial de acceso físico de Inbound (AF-03). El llavero (privadas protegidas por
        // Data Protection) vive en el directorio del llavero de Data Protection: mismo volumen, sin tabla nueva.
        services.Configure<CaeManager.Infrastructure.Inbound.OpcionesFirmaCredencialAcceso>(
            configuration.GetSection(CaeManager.Infrastructure.Inbound.OpcionesFirmaCredencialAcceso.Seccion));
        services.AddScoped<CaeManager.Application.Plataforma.IConsultaRotacionCarnes,
            CaeManager.Infrastructure.Inbound.ConsultaRotacionCarnes>();
        services.AddSingleton(sp => new CaeManager.Infrastructure.Inbound.LlaveroCredencialAcceso(
            Path.Combine(CaeManager.Infrastructure.DataProtection.RegistroDataProtection.RutaAbsolutaDelLlavero(configuration, entorno),
                "llavero-credencial-acceso.json"),
            sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("CaeManager.Inbound.LlaveroCredencialAcceso"),
            sp.GetService<TimeProvider>()));
        services.AddSingleton(sp => new CaeManager.Infrastructure.Inbound.FirmanteCredencialAcceso(
            sp.GetRequiredService<CaeManager.Infrastructure.Inbound.LlaveroCredencialAcceso>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<CaeManager.Infrastructure.Inbound.OpcionesFirmaCredencialAcceso>>(),
            sp.GetService<TimeProvider>()));
        services.AddSingleton<CaeManager.Application.Inbound.CredencialesAcceso.IFirmanteCredencialAcceso>(
            sp => sp.GetRequiredService<CaeManager.Infrastructure.Inbound.FirmanteCredencialAcceso>());
        services.AddSingleton<CaeManager.Application.Inbound.CredencialesAcceso.IAdministradorLlaveroCredencialAcceso>(
            sp => sp.GetRequiredService<CaeManager.Infrastructure.Inbound.FirmanteCredencialAcceso>());

        // Fase F: comprobación horaria y aviso agregado por destinatario (solo campana, sin correo en v1) de
        // gestiones urgentes de visita — reutiliza el criterio de Mi trabajo,
        // sin interruptor de configuración propio (a diferencia del resumen
        // de alertas por correo, no manda nada fuera de la aplicación).
        services.AddHostedService<Visitas.VigilanciaVisitasUrgentesHostedService>();
        // HO-084-01 (REC-084, DEC-35): barrido automático de retención. Sin
        // interruptor de configuración propio, igual que arriba — con
        // política activa detecta y propone (como el botón "Buscar" manual);
        // sin política, diagnostica sin crear nada. Ver el comentario de
        // clase de RetencionHostedService para la interpretación de DEC-35
        // fijada aquí (no automatiza la destrucción, solo el barrido).
        services.AddHostedService<Retencion.RetencionHostedService>();
        // Mueve el estado de las asignaciones operativas según su vigencia. Es
        // requisito del esquema, no comodidad: los índices únicos parciales
        // filtran por Estado, así que una vigente caducada bloquearía el alta
        // de su sustituta (F1 del plan de migración).
        services.AddHostedService<Operaciones.ExpiracionAsignacionesHostedService>();
        // Cierra los Proyectos de tipo Evento cuya fecha de fin ya pasó (decisión
        // 2026-10-16), auditado como Sistema. Sin interruptor: es la regla del
        // evento, no una automatización opcional del Tenant.
        services.AddHostedService<Proyectos.CierreEventosTerminadosHostedService>();
        services.AddHostedService<Dashboard.CierreMensualCuadroDireccionHostedService>();

        // Bandeja de salida transaccional de eventos de dominio (IN-41): el puerto del productor comparte el DbContext del
        // comando (mismo SaveChanges); el despachador recorre los Tenants uno a uno, por elección de líder.
        services.AddScoped<CaeManager.Application.BandejaSalida.IBandejaSalidaEventos, RegistroDeEventos>();
        services.AddSingleton<CaeManager.Infrastructure.BandejaSalida.DespachadorBandejaSalida>();
        services.AgregarCumplimientoInbound();
        services.AgregarSuscriptor<SuscriptorSalidasIngesta>();
        services.AgregarSuscriptor<CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.SuscriptorConclusionAptitudCorregida>();
        services.AddHostedService<CaeManager.Infrastructure.BandejaSalida.DespachadorBandejaSalidaHostedService>();

        // Servicio diario de caducidades de Inbound (IN-42): emite DocumentoCaducado y DocumentoPorVencer en la bandeja de cada
        // Tenant con C-1 encendida, una vez por día de negocio y por elección de líder.
        services.AddScoped<CaeManager.Application.BandejaSalida.IClavesDeBandejaSalida, CaeManager.Infrastructure.BandejaSalida.ClavesDeBandejaSalida>();
        services.AddScoped<CaeManager.Application.Inbound.Caducidades.EmisorCaducidadesInbound>();
        services.AddScoped<EjecutorAvisosInternosInbound>();
        services.AddScoped<CaeManager.Application.Inbound.Caducidades.ICanalAvisosInternosInbound, CorreoAvisosInternosInbound>();
        services.AddHostedService<CaducidadesInboundHostedService>();
        services.AddHostedService<CaeManager.Infrastructure.Inbound.Validacion.AplicacionDecisionesInboundHostedService>();

        // Cola y relleno del estado materializado (PR 4b del plan): una sola ranura la procesa, por elección de líder.
        services.AddHostedService<CaeManager.Infrastructure.EstadoMaterializado.ColaEstadoMaterializadoHostedService>();
        // Pasada de medianoche de Madrid, reposición al arrancar y cotejo nocturno (PR 5 del plan), también por líder.
        services.AddHostedService<CaeManager.Infrastructure.EstadoMaterializado.CambioDeDiaEstadoMaterializadoHostedService>();

        // Cierre automático de las conversaciones que llevan 4 días Resueltas (decisión de producto 2026-10-17, hueco 2 de
        // Comunicaciones), auditado como Sistema. Sin interruptor: es la regla de la bandeja, no una automatización opcional.
        services.AddHostedService<Comunicaciones.CierreConversacionesResueltasHostedService>();

        // Conciliación de la regla A-1 (acreditaciones de los Documentos de Empresa en todos los Centros de plataforma
        // de su Empresa): una pasada al arrancar, solo si quien despliega la enciende. Apagada por defecto (ver
        // ConciliacionAcreditacionesEmpresaOptions): cuándo corre en producción no lo decide el código. Y bloqueada mientras
        // no exista la confirmación de un Gestor CAE para los Pendientes que crea (D-4, #2005): encenderla hace fallar el arranque.
        var opcionesConciliacionAcreditaciones = new Documentos.ConciliacionAcreditacionesEmpresaOptions();
        configuration.GetSection(Documentos.ConciliacionAcreditacionesEmpresaOptions.SeccionConfiguracion)
            .Bind(opcionesConciliacionAcreditaciones);
        if (Documentos.ConciliacionAcreditacionesEmpresaOptions.DebeRegistrarse(opcionesConciliacionAcreditaciones))
        {
            services.AddSingleton(opcionesConciliacionAcreditaciones);
            services.AddHostedService<Documentos.ConciliacionAcreditacionesEmpresaHostedService>();
        }

        // Tramo 1 bis del MVP-1 de formatos (corte mínimo, 2026-08-14):
        // sondeo del sumario diario del BOE. El cliente HTTP se registra
        // siempre (barato, sin llamadas hasta que alguien lo invoca); el
        // BackgroundService que sí llama a boe.es en cada ciclo se registra
        // solo si está activo — apagado por defecto (ver
        // VigilanciaNormativaBoeOptions), mismo motivo que Graph/WhatsApp:
        // manda algo fuera de la aplicación.
        services.AddHttpClient<CaeManager.Application.VigilanciaNormativa.IBoeSumarioClient, CaeManager.Infrastructure.VigilanciaNormativa.BoeSumarioClient>(
                cliente => cliente.BaseAddress = new Uri("https://www.boe.es/"))
            .AplicarResilienciaHttp(TimeSpan.FromSeconds(30));

        var opcionesVigilanciaNormativaBoe = new CaeManager.Infrastructure.VigilanciaNormativa.VigilanciaNormativaBoeOptions();
        configuration.GetSection(CaeManager.Infrastructure.VigilanciaNormativa.VigilanciaNormativaBoeOptions.SeccionConfiguracion)
            .Bind(opcionesVigilanciaNormativaBoe);
        services.Configure<CaeManager.Infrastructure.VigilanciaNormativa.VigilanciaNormativaBoeOptions>(
            configuration.GetSection(CaeManager.Infrastructure.VigilanciaNormativa.VigilanciaNormativaBoeOptions.SeccionConfiguracion));

        if (opcionesVigilanciaNormativaBoe.Activa)
            services.AddHostedService<CaeManager.Infrastructure.VigilanciaNormativa.VigilanciaNormativaBoeHostedService>();

        // Timeouts explícitos en todos los HttpClient de IA/Graph (P0-9 de
        // Project-Hydra-Negocio/MATURITY_REVIEW.md): el procesador de la cola de IA es
        // secuencial, así que una llamada colgada al proveedor detenía la cola
        // de TODOS los tenants durante los 100 s del default de HttpClient.
        // 60 s para el chat (interactivo: si tarda más, ya está roto para el
        // usuario) y 120 s para OCR/extracción sobre PDFs grandes.
        //
        // Reintento + circuit breaker (P1-16 de Project-Hydra-Negocio/MATURITY_REVIEW.md,
        // AddStandardResilienceHandler sobre Polly — mismo paquete que
        // Project-Hydra-Negocio/tecnico/ARQUITECTURA-INTEGRACIONES.md § 6.1 ya preveía para la futura
        // Plataforma de Integraciones). HttpClient.Timeout pasa a
        // Timeout.InfiniteTimeSpan: con el handler de resiliencia añadido,
        // ese timeout envolvería TODO el pipeline (reintentos incluidos) y
        // cortaría el primer reintento a medias — el límite real ahora lo
        // pone AplicarResilienciaHttp. MaxRetryAttempts baja a 2 (no el 3
        // por defecto): con el intento inicial serían hasta 4 intentos
        // completos, y para el cliente de chat (60 s/intento) eso son ~4
        // minutos de colgado — justo lo que el Timeout de P0-9 quería
        // evitar. TotalRequestTimeout al doble del intento acota el peor
        // caso a ~2x en vez de dejar que reintentos + backoff se disparen.
        // Transitorio: AddHttpMessageHandler<T> resuelve una instancia por cliente HTTP.
        services.AddTransient<ContadorLlamadasProveedorIaHandler>();
        services.Configure<AnthropicOptions>(configuration.GetSection(AnthropicOptions.SeccionConfiguracion));
        services.AddOptions<CaeManager.Application.AsistenteIa.AsistenteConsultaOptions>()
            .Bind(configuration.GetSection(CaeManager.Application.AsistenteIa.AsistenteConsultaOptions.SeccionConfiguracion))
            .Validate(o => o.EsValida(), "Los límites de Consulta deben ser positivos y el historial debe admitir la pregunta.")
            .ValidateOnStart();
        services.AddHttpClient<IAsistenteIaService, AnthropicAsistenteIaService>(
                cliente => cliente.Timeout = Timeout.InfiniteTimeSpan)
            .AplicarResilienciaHttpIa(CaeManager.Infrastructure.AsistenteIa.PlazosAnthropic.Asistente);
        services.AddAsistenteDePruebas(configuration, entorno);
        // El cliente de Anthropic es ahora el respaldo: el servicio que ve Application es el compositor
        // que prueba primero el parser local (ITA/RNT/TC2 con texto digital) y solo si el documento no
        // cuadra llama a este cliente. Por eso se registra por su tipo concreto, no por la interfaz.
        services.AddHttpClient<AnthropicExtraccionTrabajadoresIaService>(
                cliente => cliente.Timeout = Timeout.InfiniteTimeSpan)
            .AplicarResilienciaHttpIa(CaeManager.Infrastructure.AsistenteIa.PlazosAnthropic.Trabajadores);
        services.AddTransient<IExtraccionTrabajadoresIaService>(proveedor =>
            new CaeManager.Application.Trabajadores.Extraccion.ExtraccionTrabajadoresConParserLocalService(
                proveedor.GetRequiredService<CaeManager.Application.Trabajadores.Extraccion.IExtractorTrabajadoresLocal>(),
                proveedor.GetRequiredService<AnthropicExtraccionTrabajadoresIaService>(),
                proveedor.GetRequiredService<CaeManager.Application.DocumentosIa.IReservaLecturasIa>(),
                proveedor.GetRequiredService<Microsoft.Extensions.Logging.ILogger<CaeManager.Application.Trabajadores.Extraccion.ExtraccionTrabajadoresConParserLocalService>>()));
        services.AddHttpClient<IDeteccionVisitaCorreoService, AnthropicDeteccionVisitaCorreoService>(
                cliente => cliente.Timeout = Timeout.InfiniteTimeSpan)
            .AplicarResilienciaHttpIa(CaeManager.Infrastructure.AsistenteIa.PlazosAnthropic.VisitaCorreo);
        services.AddHttpClient<CaeManager.Application.Comunicaciones.Deteccion.IDeteccionGestionCorreoService, AnthropicDeteccionGestionCorreoService>(
                cliente => cliente.Timeout = Timeout.InfiniteTimeSpan)
            .AplicarResilienciaHttpIa(CaeManager.Infrastructure.AsistenteIa.PlazosAnthropic.GestionCorreo);
        services.AddHttpClient<CaeManager.Application.Comunicaciones.Deteccion.IDeteccionRelevanciaCaeService, AnthropicDeteccionRelevanciaCaeService>(
                cliente => cliente.Timeout = Timeout.InfiniteTimeSpan)
            .AplicarResilienciaHttpIa(CaeManager.Infrastructure.AsistenteIa.PlazosAnthropic.RelevanciaCae);
        // Las decisiones cerradas usan la misma configuración de Anthropic.
        services.AddHttpClient<CaeManager.Application.AsistenteIa.Decisiones.IDecisionesCerradasAsistenteService, AnthropicDecisionesCerradasService>(
                cliente => cliente.Timeout = Timeout.InfiniteTimeSpan)
            .AplicarResilienciaHttpIa(CaeManager.Infrastructure.AsistenteIa.PlazosAnthropic.DecisionesCerradas);
        // IExtraccionMetadatosDocumentoIaService (Fase 38) ya no tiene una
        // implementación directa de Anthropic aquí — RouterExtraccionMetadatosDocumentoIaService
        // (Application) la satisface delegando en IDocumentAIRouterService,
        // registrada en ApplicationServiceCollectionExtensions.
        //
        // El doble documental solo se registra cuando lo activa la fixture E2E.
        if (configuration.GetValue<bool>("DocumentosIa:ProveedorFalsoActivo"))
            services.AddSingleton<IDocumentAIProvider, ProveedorFalsoDocumentAI>();

        services.AddHttpClient<AnthropicDocumentAIProvider>(
                cliente => cliente.Timeout = Timeout.InfiniteTimeSpan)
            .AplicarResilienciaHttpIa(CaeManager.Infrastructure.AsistenteIa.PlazosAnthropic.Documentos);
        services.AddScoped<IDocumentAIProvider>(sp => sp.GetRequiredService<AnthropicDocumentAIProvider>());

        // Horizonte 1.7 ("Billing mínimo viable") — StripePaymentProvider es
        // el único IPaymentProvider real (ver su comentario sobre por qué no
        // hay una implementación de GoCardless todavía). Sin
        // StripeOptions.ApiKey/WebhookSecret configurados, cada método
        // devuelve un Result fallido controlado — mismo patrón "inerte por
        // defecto" que los proveedores de IA de arriba. No usa
        // AddHttpClient<T>: StripeClient gestiona su propio HttpClient
        // internamente (SDK oficial), igual que el resto de SDKs con typed
        // client propio de este proyecto (AWSSDK.*).
        services.Configure<StripeOptions>(configuration.GetSection(StripeOptions.SeccionConfiguracion));
        services.AddScoped<IPaymentProvider, StripePaymentProvider>();

        // Buzón de dinahosting (info@talveg.es) por SMTP — no Microsoft Graph:
        // el MX de talveg.es resuelve a mail.talveg.es, no a Exchange Online.
        services.Configure<SmtpEmailOptions>(configuration.GetSection(SmtpEmailOptions.SeccionConfiguracion));
        services.AddScoped<SmtpEmailService>();
        services.AddScoped<IEmailService>(sp =>
            ActivatorUtilities.CreateInstance<GuardaEnvioEmailService>(sp, sp.GetRequiredService<SmtpEmailService>()));

        services.Configure<OpcionesInvitacionAltaTec>(configuration.GetSection(OpcionesInvitacionAltaTec.Seccion));
        services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.ICorreoInvitacionAltaTec>(sp =>
        {
            var invitacion = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<OpcionesInvitacionAltaTec>>().Value;
            var alta = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<CaeManager.Application.AltaAutonoma.AltaAutonomaOptions>>().Value;
            var smtp = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<SmtpEmailOptions>>().Value;
            return new CorreoInvitacionAltaTec(
                sp.GetRequiredService<IEmailService>(),
                invitacion.Habilitada && alta.Habilitada,
                UrlBasePublica.Normalizar(smtp.UrlBasePublica, exigirHttps: !entorno.IsDevelopment()));
        });

        // Guarda de envío (C-04, decisión D-2): cerrada por defecto en todo entorno, porque staging
        // arranca como Production. Vale para SMTP y para Microsoft 365. Un valor inválido impide arrancar.
        services.AddOptions<EnvioCorreoOptions>()
            .Bind(configuration.GetSection(EnvioCorreoOptions.SeccionConfiguracion))
            .Validate(o => o.EsValida(),
                $"La sección {EnvioCorreoOptions.SeccionConfiguracion} no es válida: Modo tiene que ser Cerrado, SoloPermitidos o Abierto; " +
                "SoloPermitidos exige DestinatariosPermitidos con direcciones exactas y Abierto no admite lista.")
            .ValidateOnStart();
        services.AddHostedService<AvisoGuardaEnvioCorreoHostedService>();

        // A quién vuelve la respuesta de una reclamación enviada por SMTP
        // (decisión D3): al Gestor CAE que la emite. Scoped porque resuelve la
        // identidad de la sesión.
        services.AddScoped<ICorreoDelActorReal, CorreoDelActorRealDesdeIdentity>();

        // Resumen de alertas de vencimiento por correo (Issue #2), a las 7:00
        // de Madrid: apagado por defecto — ver AlertasPorCorreoOptions. Independiente
        // de si Smtp:* está configurado (IEmailService ya degrada solo si
        // no lo está); este interruptor decide si el job en sí corre.
        var opcionesAlertasPorCorreo = new AlertasPorCorreoOptions();
        configuration.GetSection(AlertasPorCorreoOptions.SeccionConfiguracion).Bind(opcionesAlertasPorCorreo);
        services.Configure<AlertasPorCorreoOptions>(configuration.GetSection(AlertasPorCorreoOptions.SeccionConfiguracion));

        if (opcionesAlertasPorCorreo.Activo)
            services.AddHostedService<EnvioAlertasVencimientoHostedService>();

        // Comunicaciones (P2 #26): apagado por defecto — ver ComunicacionesOptions.
        services.Configure<ComunicacionesOptions>(configuration.GetSection(ComunicacionesOptions.SeccionConfiguracion));
        services.AddSingleton<CaeManager.Application.Common.IDisponibilidadComunicaciones, DisponibilidadComunicaciones>();
        // Fase G: mismo "Comunicaciones" — ver ComunicacionesRemitenteOptions (Application.Common).
        services.Configure<ComunicacionesRemitenteOptions>(configuration.GetSection(ComunicacionesRemitenteOptions.SeccionConfiguracion));
        services.Configure<CaeManager.Application.Comunicaciones.CalendariosOperadorCaeOptions>(
            configuration.GetSection(CaeManager.Application.Comunicaciones.CalendariosOperadorCaeOptions.Seccion));
        services.AddScoped<CaeManager.Application.Comunicaciones.IContextoOperativoConversacionService, Comunicaciones.ContextoOperativoConversacionService>();
        services.AddScoped<CaeManager.Application.Comunicaciones.PlazosConversacionService>();
        services.AddHostedService<Comunicaciones.AvisosConversacionesCriticasHostedService>();
        // Propone (nunca envía) un recordatorio a los 2 días laborables de espera de respuesta externa (decisión de producto
        // 2026-10-17); el Gestor CAE lo aprueba o lo descarta. Auditado como Sistema; sin interruptor por Tenant.
        services.AddHostedService<Comunicaciones.PropuestaRecordatoriosConversacionHostedService>();
        services.AddOptions<OpcionesLimitesImportacion>()
            .Bind(configuration.GetSection(OpcionesLimitesImportacion.Seccion))
            .Validate(o => o.EsValida(),
                "La sección LimitesImportacion no es válida: los topes tienen que ser positivos, el tope por Tenant no puede superar el global y EsperaSegundos debe estar entre 0 y 300.")
            .ValidateOnStart();
        services.AddSingleton<LimitadorAnalisisImportacion>();
        services.Configure<OpcionesPlantillaCaeCompleta>(configuration.GetSection(OpcionesPlantillaCaeCompleta.Seccion));
        // Sin ValidateOnStart a propósito: un entorno que no usa la plantilla CAE completa tiene que poder arrancar.
        // La ausencia se hace visible en /salud y en la pantalla de Importación.
        services.AddSingleton<IPlantillaCaeCompletaConfigurada, PlantillaCaeCompletaConfigurada>();
        services.AddScoped<IExcelImportacionParser, ClosedXmlImportacionParser>();
        services.AddScoped<IPlantillaClientesService, ClosedXmlPlantillaClientesService>();
        services.AddScoped<IPlantillaDocumentosService, ClosedXmlPlantillaDocumentosService>();
        services.AddScoped<IPlantillaCombinadaService, ClosedXmlPlantillaCombinadaService>();
        services.AddScoped<IPlantillaMaestraService, ClosedXmlPlantillaMaestraService>();
        services.AddScoped<CaeManager.Application.Inbound.ContratosAcceso.Commands.ImportarEmpresasContratistas.ILectorEmpresasContratistasXlsx,
            Inbound.Importacion.ClosedXmlLectorEmpresasContratistas>();

        return services;
    }

    /// <summary>
    /// Reintento + circuit breaker estándar (Polly vía
    /// <c>AddStandardResilienceHandler</c>, P1-16 de
    /// Project-Hydra-Negocio/MATURITY_REVIEW.md) para un HttpClient cuyo Timeout ya
    /// se dejó en <see cref="Timeout.InfiniteTimeSpan"/> por el llamador —
    /// el límite de tiempo real lo pone este método, no
    /// <c>HttpClient.Timeout</c> (que envolvería todo el pipeline,
    /// reintentos incluidos, y cortaría el primero a medias).
    ///
    /// <see cref="HttpTimeoutStrategyOptions.Timeout"/> de intento = el
    /// timeout que tenía cada cliente antes de P1-16 (no cambia cuánto
    /// puede tardar un intento). <c>MaxRetryAttempts</c> baja a 2 frente al
    /// valor por defecto (3) para no reintroducir el colgado largo que
    /// P0-9 cerró en el cliente de chat interactivo. El total se acota al
    /// doble del intento, y el <c>SamplingDuration</c> del circuit breaker
    /// al triple — la validación de <c>HttpStandardResilienceOptions</c>
    /// exige que sea al menos el doble del timeout de intento.
    /// </summary>
    private static IHttpStandardResiliencePipelineBuilder AplicarResilienciaHttp(this IHttpClientBuilder constructor, TimeSpan timeoutPorIntento) =>
        constructor.AddStandardResilienceHandler(opciones =>
        {
            opciones.AttemptTimeout.Timeout = timeoutPorIntento;
            opciones.TotalRequestTimeout.Timeout = timeoutPorIntento * 2;
            opciones.CircuitBreaker.SamplingDuration = timeoutPorIntento * 3;
            opciones.Retry.MaxRetryAttempts = 2;
        });

    /// <summary>
    /// <see cref="AplicarResilienciaHttp"/> para los clientes que envían mensajes: mismos timeouts y circuit
    /// breaker, y las lecturas se reintentan igual; un POST, solo si no llegó a procesarse (ver <see cref="Integraciones.ReintentoSinRepetirEnvios"/>).
    /// </summary>
    private static IHttpStandardResiliencePipelineBuilder AplicarResilienciaHttpSinRepetirEnvios(
        this IHttpClientBuilder constructor, TimeSpan timeoutPorIntento) =>
        constructor.AplicarResilienciaHttp(timeoutPorIntento)
            .Configure(opciones => Integraciones.ReintentoSinRepetirEnvios.Restringir(opciones.Retry));

    /// <summary>
    /// Resiliencia para un cliente que llama a un proveedor de IA de pago.
    /// Igual que <see cref="AplicarResilienciaHttp"/> salvo en cuándo se
    /// reintenta, y esa diferencia es el punto.
    ///
    /// El reintento estándar trata igual un 429 que un 500 que un timeout,
    /// porque para un servicio idempotente da lo mismo. Aquí no da lo mismo:
    /// ninguno de los tres proveedores garantiza idempotencia en estos
    /// endpoints, así que un POST que se reintenta tras un timeout o un 5xx
    /// puede haberse procesado ya del otro lado — y entonces el reintento no
    /// recupera nada, duplica el cobro y vuelve a transmitir el documento. Con
    /// hasta tres intentos HTTP multiplicados por los tres del trabajo durable,
    /// un solo encargo podía llegar a nueve ejecuciones facturables.
    ///
    /// Solo se reintenta el <b>429</b> (ver <see cref="ReintentoProveedorIa"/>,
    /// donde vive el predicado para que sea comprobable): es la única respuesta
    /// que dice de forma explícita que la petición NO se procesó, y trae
    /// <c>Retry-After</c>, que el manejador estándar respeta. Un intento
    /// adicional basta — si el segundo también choca contra el límite, insistir
    /// en el mismo instante solo empeora la congestión.
    ///
    /// Lo demás no se pierde: sigue habiendo reintento, pero en las capas donde
    /// es visible y queda contabilizado — el fallback al siguiente proveedor
    /// del router (que además cambia de destinatario, así que no repite una
    /// petición que quizá ya se cobró) y los intentos de
    /// <c>TrabajoAnalisisDocumento</c>, que se registran en la cola. Mover el
    /// reintento de un nivel invisible a otro auditable es justamente lo que
    /// permite ver el gasto en vez de descubrirlo en la factura.
    ///
    /// <see cref="ContadorLlamadasProveedorIaHandler"/> se añade DESPUÉS del
    /// manejador de resiliencia para quedar por dentro de él, y así contar
    /// también los reintentos.
    /// </summary>
    private static IHttpClientBuilder AplicarResilienciaHttpIa(this IHttpClientBuilder constructor, TimeSpan timeoutPorIntento)
    {
        constructor.AddStandardResilienceHandler(opciones =>
        {
            opciones.AttemptTimeout.Timeout = timeoutPorIntento;
            opciones.TotalRequestTimeout.Timeout = timeoutPorIntento * 2;
            opciones.CircuitBreaker.SamplingDuration = timeoutPorIntento * 3;
            opciones.Retry.MaxRetryAttempts = 1;
            opciones.Retry.ShouldHandle = argumentos => ValueTask.FromResult(
                ReintentoProveedorIa.EsSeguroReintentar(argumentos.Outcome.Result));
        });

        return constructor.AddHttpMessageHandler<ContadorLlamadasProveedorIaHandler>();
    }

    /// <summary>
    /// Clave de configuración que permite arrancar el tráfico con la identidad
    /// administrativa. Es una opción <b>insegura</b> y se llama como se llama
    /// para que nadie la ponga sin leer qué apaga. En Production no vale nunca:
    /// ver <see cref="RechazarIdentidadAdministrativaEnProduccion"/>.
    /// </summary>
    internal const string ClaveDegradacionInsegura = "Rls:PermitirIdentidadAdministrativaInsegura";

    /// <summary>
    /// Guarda dura del hallazgo S-B-6 (auditoría 2026-10-28; ASVS V14.1): con
    /// <c>ASPNETCORE_ENVIRONMENT=Production</c> —el del contenedor de staging y de
    /// producción, fijado en el Dockerfile— el arranque se niega si
    /// <see cref="ClaveDegradacionInsegura"/> vale <c>true</c>, haya o no conexión
    /// de runtime. Antes solo lo impedía la lista blanca de secretos de
    /// <c>deploy/ci-deploy.sh</c>, que no cubre un <c>.env</c> editado a mano.
    /// La guarda se apoya en el nombre del entorno: un <c>.env</c> que además cambie
    /// <c>ASPNETCORE_ENVIRONMENT</c> a Development la esquiva, igual que ya esquivaba la
    /// exigencia de conexión de runtime de <see cref="ResolverCadenaDeTrafico"/>. Fijar el
    /// entorno del contenedor corresponde al despliegue, no a esta comprobación.
    /// </summary>
    public static void RechazarIdentidadAdministrativaEnProduccion(IConfiguration configuration, IHostEnvironment entorno)
    {
        if (entorno.IsProduction() && configuration.GetValue(ClaveDegradacionInsegura, defaultValue: false))
            throw new InvalidOperationException(
                $"{ClaveDegradacionInsegura}=true está prohibido en Production: el tráfico podría correr con una " +
                "identidad de PostgreSQL exenta de RLS. Quita la clave y configura ConnectionStrings:CaeManagerDbRuntime.");
    }

    /// <summary>
    /// Con qué identidad conecta el tráfico. Función pura de (configuración,
    /// entorno) para que la decisión se pueda probar sin montar un host.
    ///
    /// <para>
    /// Si hay <c>CaeManagerDbRuntime</c>, esa. Si no, en desarrollo se cae al
    /// rol propietario sin ceremonia —es el flujo del desarrollo local: la app con
    /// <c>dotnet run</c> en Development contra el PostgreSQL de
    /// <c>docker-compose.yml</c>, con la cadena propietaria de <c>appsettings.json</c>;
    /// el arnés E2E define además la de runtime y sirve el tráfico como
    /// <c>cae_app_runtime</c>—, y fuera de
    /// desarrollo hace falta decirlo a propósito con
    /// <see cref="ClaveDegradacionInsegura"/>; sin esa declaración, el arranque
    /// se niega. En Production la declaración tampoco vale: se niega siempre
    /// (<see cref="RechazarIdentidadAdministrativaEnProduccion"/>).
    /// </para>
    ///
    /// <para>
    /// <b>Por qué abortar y no seguir avisando.</b> Un log de advertencia en el
    /// arranque no lo lee nadie a las tres semanas, y el sistema queda
    /// aparentemente sano mientras su segunda línea de aislamiento no existe.
    /// El coste de equivocarse en cada dirección no es simétrico: un arranque
    /// que falla se ve en el acto y se arregla en minutos; un aislamiento
    /// apagado en silencio no se ve hasta que alguien lee datos de otro tenant.
    /// </para>
    /// </summary>
    public static string ResolverCadenaDeTrafico(IConfiguration configuration, IHostEnvironment entorno)
    {
        RechazarIdentidadAdministrativaEnProduccion(configuration, entorno);
        var cadenaRuntime = configuration.GetConnectionString("CaeManagerDbRuntime");
        if (!string.IsNullOrWhiteSpace(cadenaRuntime))
            return cadenaRuntime;

        var cadenaPropietario = configuration.GetConnectionString("CaeManagerDb");

        if (!entorno.IsDevelopment() && !configuration.GetValue(ClaveDegradacionInsegura, defaultValue: false))
            throw new InvalidOperationException(
                $"Falta ConnectionStrings:CaeManagerDbRuntime en el entorno '{entorno.EnvironmentName}'. " +
                "El tráfico se ejecutaría con el rol propietario de la base, exento de RLS: como " +
                "superusuario o con BYPASSRLS, PostgreSQL no le aplica ninguna política ni con FORCE ROW " +
                "LEVEL SECURITY, y como propietario ordinario solo en las tablas con FORCE. El aislamiento " +
                "por tenant quedaría a merced del filtro global de EF Core. Configura la conexión del rol " +
                "restringido cae_app_runtime (deploy/bootstrap/roles-de-cluster.sql) o, si de verdad " +
                $"quieres arrancar sin esa protección, declara {ClaveDegradacionInsegura}=true.");

        // Vacía cuenta como ausente, igual que la de runtime: el contenedor app
        // de staging y producción la recibe vacía a propósito (P0-2), y un ""
        // devuelto aquí no fallaba hasta el primer OpenAsync.
        return !string.IsNullOrWhiteSpace(cadenaPropietario)
            ? cadenaPropietario
            : throw new InvalidOperationException(
                "No hay ninguna conexión PostgreSQL configurada: ni ConnectionStrings:CaeManagerDbRuntime " +
                "ni ConnectionStrings:CaeManagerDb.");
    }
}
