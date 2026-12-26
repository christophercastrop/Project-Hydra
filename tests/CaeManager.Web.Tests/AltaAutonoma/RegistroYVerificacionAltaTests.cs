using System.Collections.Concurrent;
using Bunit;
using CaeManager.Application.AltaAutonoma;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Common;
using CaeManager.Web.Features.AltaAutonoma.Registro;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Web.Tests.AltaAutonoma;

/// <summary>
/// Antienumeración y uso único del registro del alta autónoma (A3), en la parte que vive en la Web:
/// <list type="bullet">
/// <item>la cola corta en tres registros por correo y hora sin decirlo a quien registra (<c>Encolar</c> no devuelve
/// nada), y el cupo de un correo no toca el de otro;</item>
/// <item>abrir el enlace de verificación (GET) no verifica: solo pinta el botón, y el token viaja en el formulario.</item>
/// </list>
/// </summary>
public class RegistroYVerificacionAltaTests : BunitContext
{
    private static readonly Uri Base = new("https://app.example/");

    private readonly AccesoQueCuenta _acceso = new();

    public RegistroYVerificacionAltaTests()
    {
        Services.AddLocalization();
        Services.AddSingleton(Options.Create(new AltaAutonomaOptions { Habilitada = true }));
        Services.AddSingleton<IAccesoSolicitudesAlta>(_acceso);
        Services.AddSingleton<IExistenciaCuentaPorCorreo>(new SinCuentas());
        Services.AddSingleton<IRemitenteCorreoAlta>(new RemitenteNulo());
        Services.AddSingleton<IPreparacionContrasenaAlta>(new ContrasenasFalsas());
        Services.AddSingleton(TimeProvider.System);
        Services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>));
        Services.AddSingleton<ServicioRegistroAlta>();
    }

    [Fact]
    public void Abrir_el_enlace_no_verifica_y_el_token_va_en_el_formulario()
    {
        var token = ServicioRegistroAlta.NuevoToken();
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .NavigateTo($"alta/verificar?token={token}");

        var corte = Render<VerificarCorreoAlta>();

        _acceso.Verificaciones.Should().BeEmpty("un antivirus o una vista previa que abre el enlace no gasta el uso único");
        corte.Find("form[method=post] button[type=submit]").Should().NotBeNull();
        corte.Find("form input[type=hidden]").GetAttribute("value").Should().Be(token);
    }

    [Fact]
    public void El_formulario_de_verificacion_pide_la_contrasena_y_no_la_rellena()
    {
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .NavigateTo($"alta/verificar?token={ServicioRegistroAlta.NuevoToken()}");

        var corte = Render<VerificarCorreoAlta>();

        var campo = corte.Find("form input#alta-verificar-contrasena");
        campo.GetAttribute("type").Should().Be("password");
        campo.GetAttribute("autocomplete").Should().Be("current-password");
        (campo.GetAttribute("value") ?? string.Empty).Should().BeEmpty();
        corte.Find("label[for=alta-verificar-contrasena]").Should().NotBeNull();
    }

    [Fact]
    public async Task Una_contrasena_que_no_casa_vuelve_a_pintar_el_formulario_con_la_alerta_generica_y_sin_gastar_el_enlace()
    {
        var token = ServicioRegistroAlta.NuevoToken();
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .NavigateTo($"alta/verificar?token={token}");
        var corte = Render<VerificarCorreoAlta>();

        await corte.Find("#alta-verificar-contrasena").ChangeAsync("la-mala");
        await corte.Find("form").SubmitAsync();

        _acceso.Consultas.Should().ContainSingle();
        _acceso.Verificaciones.Should().BeEmpty("con la contraseña errónea el enlace no se gasta");
        corte.Find("[role=alert]").Should().NotBeNull();
        (corte.Find("#alta-verificar-contrasena").GetAttribute("value") ?? string.Empty).Should().BeEmpty(
            "la contraseña no vuelve a la página");
        corte.Find("form input[type=hidden]").GetAttribute("value").Should().Be(token);
    }

    [Fact]
    public async Task Verificar_con_la_contrasena_buena_deja_el_credencial_en_la_cookie_y_lleva_al_paso_Empresa()
    {
        // Esta página es el único escritor de la cookie de continuación: sin ella, quien verifica gasta el enlace y se
        // queda sin poder seguir con el alta.
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Request.IsHttps = true;
        var navegacion = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var token = ServicioRegistroAlta.NuevoToken();
        navegacion.NavigateTo($"alta/verificar?token={token}");
        var corte = Render<VerificarCorreoAlta>(p => p.AddCascadingValue<Microsoft.AspNetCore.Http.HttpContext>(http));

        await corte.Find("#alta-verificar-contrasena").ChangeAsync("la-buena");
        await corte.Find("form").SubmitAsync();

        _acceso.Verificaciones.Should().ContainSingle().Which.Should().Be(token);
        var cookie = Microsoft.Net.Http.Headers.SetCookieHeaderValue.ParseList(http.Response.Headers.SetCookie.OfType<string>().ToList())
            .Should().ContainSingle(c => c.Name.Value == CookieContinuacionAlta.Nombre).Which;
        cookie.Value.Value.Should().NotBeNullOrEmpty().And.NotBe(token, "el credencial no es el token del enlace");
        cookie.Path.Value.Should().Be("/alta");
        cookie.HttpOnly.Should().BeTrue();
        new Uri(navegacion.Uri).AbsolutePath.Should().Be(OrganizacionAlta.Ruta);
    }

    [Fact]
    public void Con_la_bandera_apagada_el_enlace_de_verificacion_no_pinta_nada()
    {
        Services.AddSingleton(Options.Create(new AltaAutonomaOptions { Habilitada = false }));
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .NavigateTo($"alta/verificar?token={ServicioRegistroAlta.NuevoToken()}");

        var corte = Render<VerificarCorreoAlta>();

        corte.FindAll("form").Should().BeEmpty();
        _acceso.Consultas.Should().BeEmpty();
    }

    [Fact]
    public async Task La_cola_corta_en_tres_por_correo_sin_decirlo_a_quien_registra()
    {
        var procesados = new ConcurrentQueue<string>();
        var cola = new ColaRegistroAlta(
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System, NullLogger<ColaRegistroAlta>.Instance)
        {
            ProcesadorDePrueba = (datos, _, _) =>
            {
                procesados.Enqueue(datos.Correo);
                return Task.CompletedTask;
            },
        };

        await cola.StartAsync(CancellationToken.None);
        try
        {
            // Encolar no devuelve nada: la página no puede distinguir un registro aceptado de uno descartado.
            typeof(ColaRegistroAlta).GetMethod(nameof(ColaRegistroAlta.Encolar))!.ReturnType.Should().Be(typeof(void));

            for (var i = 0; i < 5; i++)
                cola.Encolar(Datos("ana@empresa.test"), SolicitudAlta.NormalizarCorreo("ana@empresa.test"), Base);
            cola.Encolar(Datos("otra@empresa.test"), SolicitudAlta.NormalizarCorreo("otra@empresa.test"), Base);

            var limite = DateTime.UtcNow.AddSeconds(10);
            while (procesados.Count < 4 && DateTime.UtcNow < limite)
                await Task.Delay(20);
            await Task.Delay(100);

            procesados.Count(c => c == "ana@empresa.test").Should().Be(3, "tres registros por correo y hora");
            procesados.Count(c => c == "otra@empresa.test").Should().Be(1, "el cupo de un correo no toca el de otro");
        }
        finally
        {
            await cola.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task La_cola_continua_tras_un_fallo_y_registra_los_tipos_y_la_pila()
    {
        const string correo = "solicitud-privada@example.test";
        const string siguiente = "siguiente@example.test";
        var registro = new CaeManager.Web.Tests.Email.RegistroQueCapturaTodo<ColaRegistroAlta>();
        var procesada = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var servicios = new ServiceCollection().BuildServiceProvider();
        using var cola = new ColaRegistroAlta(servicios.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, registro)
        {
            ProcesadorDePrueba = (datos, _, _) =>
            {
                if (datos.Correo == correo)
                    throw new IOException($"Fallo de la solicitud {correo}", new TimeoutException("Persona Sintética"));
                procesada.SetResult(datos.Correo);
                return Task.CompletedTask;
            },
        };
        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await cola.StartAsync(limite.Token);
        try
        {
            cola.Encolar(Datos(correo), correo, Base);
            cola.Encolar(Datos(siguiente), siguiente, Base);
            (await procesada.Task.WaitAsync(limite.Token)).Should().Be(siguiente);
        }
        finally
        {
            await cola.StopAsync(limite.Token);
        }

        registro.DebeEstarLimpioDeDatosPersonales(correo, "Persona Sintética", siguiente);
        registro.Entradas.Should().ContainSingle().Which.Contenido.Should().Contain(nameof(IOException))
            .And.Contain(nameof(TimeoutException)).And.Contain(nameof(La_cola_continua_tras_un_fallo_y_registra_los_tipos_y_la_pila));
    }

    [Fact]
    public async Task Un_registro_cuyo_envio_falla_devuelve_su_plaza_y_la_suma_de_intentos_sigue_acotada()
    {
        const string correo = "ana@empresa.test";
        const int maximo = CaeManager.Web.Services.LimiteSolicitudesPorCuenta.MaximoPorVentana
            + CaeManager.Web.Services.LimiteSolicitudesPorCuenta.MaximoDevolucionesPorVentana;
        var intentos = 0;
        using var servicios = new ServiceCollection().BuildServiceProvider();
        using var cola = new ColaRegistroAlta(
            servicios.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, NullLogger<ColaRegistroAlta>.Instance)
        {
            ProcesadorDePrueba = (_, _, _) =>
            {
                Interlocked.Increment(ref intentos);
                throw new IOException("El correo no está disponible.");
            },
        };

        await cola.StartAsync(CancellationToken.None);
        try
        {
            var limite = DateTime.UtcNow.AddSeconds(10);
            while (Volatile.Read(ref intentos) < maximo && DateTime.UtcNow < limite)
            {
                cola.Encolar(Datos(correo), SolicitudAlta.NormalizarCorreo(correo), Base);
                await Task.Delay(10);
            }

            for (var i = 0; i < 10; i++)
            {
                cola.Encolar(Datos(correo), SolicitudAlta.NormalizarCorreo(correo), Base);
                await Task.Delay(20);
            }
        }
        finally
        {
            await cola.StopAsync(CancellationToken.None);
        }

        intentos.Should().Be(maximo, "tres plazas y tres devoluciones por correo y hora, por mucho que falle el envío");
    }

    [Fact]
    public async Task Al_parar_se_atienden_los_registros_que_ya_estaban_encolados()
    {
        var procesados = new ConcurrentQueue<string>();
        using var servicios = new ServiceCollection().BuildServiceProvider();
        using var cola = new ColaRegistroAlta(
            servicios.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, NullLogger<ColaRegistroAlta>.Instance)
        {
            PlazoAlParar = TimeSpan.FromSeconds(20),
            ProcesadorDePrueba = async (datos, _, ct) =>
            {
                await Task.Delay(20, ct);
                procesados.Enqueue(datos.Correo);
            },
        };
        for (var i = 0; i < 5; i++)
            cola.Encolar(Datos($"cuenta{i}@empresa.test"), SolicitudAlta.NormalizarCorreo($"cuenta{i}@empresa.test"), Base);

        await cola.StartAsync(CancellationToken.None);
        await cola.StopAsync(CancellationToken.None);

        procesados.Should().HaveCount(5, "quien se registró ya vio la respuesta");
    }

    private static DatosRegistroAlta Datos(string correo) => new(correo, "AQAAAAIAAYagAAAAEHashDePrueba", "203.0.113.9", "Navegador de prueba");

    internal sealed class AccesoQueCuenta : IAccesoSolicitudesAlta
    {
        public ConcurrentQueue<string> Consultas { get; } = new();
        public ConcurrentQueue<string> Verificaciones { get; } = new();
        public ConcurrentQueue<DatosOrganizacionAlta> Completados { get; } = new();
        public ResultadoDatosOrganizacionAlta ResultadoDatos { get; set; } = ResultadoDatosOrganizacionAlta.DatosCompletos;

        public Task IniciarAsync(SolicitudAlta solicitud, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<EnlaceVerificacionAlta> ConsultarEnlaceAsync(string token, CancellationToken cancellationToken)
        {
            Consultas.Enqueue(token);
            return Task.FromResult(new EnlaceVerificacionAlta(null, "hash-guardado"));
        }

        public Task<ResultadoVerificacionCorreoAlta> VerificarCorreoAsync(
            string token, string hashContrasenaComprobado, string credencialContinuacion, CancellationToken cancellationToken)
        {
            Verificaciones.Enqueue(token);
            return Task.FromResult(ResultadoVerificacionCorreoAlta.Verificado);
        }

        public Task<TransicionDatosOrganizacionAlta> CompletarDatosOrganizacionAsync(
            string credencialContinuacion, DatosOrganizacionAlta datos, CancellationToken cancellationToken)
        {
            Completados.Enqueue(datos);
            if (ContinuacionTrasCompletar is { } siguiente)
                Continuacion = siguiente;
            return Task.FromResult(new TransicionDatosOrganizacionAlta(ResultadoDatos, Guid.NewGuid()));
        }

        /// <summary>Lo que responde la consulta del credencial de continuación (al pintar el paso «Empresa»).</summary>
        public EstadoContinuacionAlta Continuacion { get; set; } = EstadoContinuacionAlta.CorreoVerificado;

        /// <summary>Si no es nulo, el estado que queda tras un envío, como lo dejaría otra pestaña o el envío anterior.</summary>
        public EstadoContinuacionAlta? ContinuacionTrasCompletar { get; set; }

        public Task<EstadoContinuacionAlta> ConsultarContinuacionAsync(string credencialContinuacion, CancellationToken cancellationToken) =>
            Task.FromResult(Continuacion);
    }

    /// <summary>Solo «la-buena» casa con el hash que devuelve <see cref="AccesoQueCuenta"/>.</summary>
    internal sealed class ContrasenasFalsas : IPreparacionContrasenaAlta
    {
        public Task<string?> ValidarYHashearAsync(string correo, string contrasena) => Task.FromResult<string?>("hash-guardado");

        public bool Coincide(string hashContrasena, string contrasena) => hashContrasena == "hash-guardado" && contrasena == "la-buena";

        public void CompararFicticia(string? contrasena)
        {
        }
    }

    private sealed class SinCuentas : IExistenciaCuentaPorCorreo
    {
        public Task<bool> ExisteAsync(string correoNormalizado, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    private sealed class RemitenteNulo : IRemitenteCorreoAlta
    {
        public Task<Result> EnviarAsync(string destinatario, string asunto, string cuerpoHtml, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Exito());
    }
}
