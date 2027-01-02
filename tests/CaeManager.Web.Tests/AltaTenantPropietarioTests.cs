using System.Globalization;
using System.Security.Claims;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Plataforma.Queries.ObtenerIdentidadPlataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Commands.CrearTenantPropietario;
using CaeManager.Application.Tenants.Queries.EsAdministradorPlataforma;
using CaeManager.Application.Usuarios;
using CaeManager.Application.Usuarios.Commands.GenerarActivacionUsuario;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plataforma;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Plataforma.Pages;
using CaeManager.Web.Services;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CaeManager.Web.Tests;

public class AltaTenantPropietarioTests : BunitContext
{
    private readonly Mediador _mediador = new();
    private readonly Guid _origen = Guid.NewGuid();

    private sealed class Sesion(Task<AuthenticationState> estado) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => estado;
    }

    private static AuthenticationState Identidad(Guid? origen)
    {
        var identidad = new ClaimsIdentity("Prueba");
        if (origen is { } id)
            identidad.AddClaim(new Claim(TenantClaimsPrincipalFactory.TipoClaimTenantId, id.ToString()));
        return new AuthenticationState(new ClaimsPrincipal(identidad));
    }

    public AltaTenantPropietarioTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<ToastService>();
        Services.AddSingleton<IMediator>(_mediador);
        Services.AddHttpContextAccessor();
        Services.AddScoped<AuthenticationStateProvider>(_ => new Sesion(Task.FromResult(Identidad(_origen))));
        Services.AddScoped<IClienteActivoSeleccionado>(_ => new SeleccionEmpresaGestionadaDePrueba());
        Services.AddScoped<ICurrentUserService, CurrentUserService>();
        Services.AddScoped<ITenantActual, TenantActual>();
        Services.AddSingleton(SeguridadCuentaPruebas.Enlaces());
    }

    [Theory]
    [InlineData(false, null, false)]
    [InlineData(true, CapacidadPrivilegio.Aprovisionamiento, false)]
    [InlineData(true, null, true)]
    [InlineData(true, CapacidadPrivilegio.Impersonacion, true)]
    public void Sin_concesion_global_con_capacidad_activa_o_con_usuario_simulado_no_hay_formulario(
        bool global, CapacidadPrivilegio? capacidad, bool simulado)
    {
        _mediador.Global = global;
        _mediador.Capacidad = capacidad;
        _mediador.Simulado = simulado;
        var pagina = Render<AltaTenantPropietario>();
        pagina.FindAll("input").Should().BeEmpty();
        pagina.Find("[role=alert]").TextContent.Should().NotBeNullOrWhiteSpace();
        _mediador.Altas.Should().BeEmpty();
    }

    [Fact]
    public void Sin_concesion_global_y_con_otra_organizacion_seleccionada_prevalece_la_falta_de_permiso()
    {
        _mediador.Global = false;
        Services.AddScoped<IClienteActivoSeleccionado>(_ => new SeleccionEmpresaGestionadaDePrueba(Guid.NewGuid()));
        var pagina = Render<AltaTenantPropietario>();
        pagina.FindAll("[role=alert]").Should().ContainSingle().Which.TextContent.Should().Be(
            "Necesitas permiso global de administración de plataforma y una sesión normal para dar de alta una organización.");
        pagina.Markup.Should().NotContain("vuelve primero a tu organización");
        pagina.FindAll("input").Should().BeEmpty();
    }

    [Theory]
    [InlineData("es-ES", "Para dar de alta organizaciones, vuelve primero a tu organización.")]
    [InlineData("ca-ES", "Per donar d’alta organitzacions, torna primer a la teva organització.")]
    public void Con_otra_organizacion_seleccionada_avisa_antes_de_ofrecer_el_formulario(string cultura, string aviso)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
            Services.AddScoped<IClienteActivoSeleccionado>(_ => new SeleccionEmpresaGestionadaDePrueba(Guid.NewGuid()));
            var pagina = Render<AltaTenantPropietario>();
            pagina.Find("[role=alert]").TextContent.Should().Be(aviso);
            pagina.FindAll("input").Should().BeEmpty();
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    [Fact]
    public void La_seleccion_del_propio_origen_permite_el_formulario()
    {
        Services.AddScoped<IClienteActivoSeleccionado>(_ => new SeleccionEmpresaGestionadaDePrueba(_origen));
        var pagina = Render<AltaTenantPropietario>();
        pagina.FindAll("[role=alert]").Should().BeEmpty();
        pagina.FindAll(".campo input").Should().HaveCount(5);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Sin_origen_valido_no_ofrece_el_formulario_aunque_coincidan_los_identificadores(bool vacio)
    {
        Services.AddScoped<AuthenticationStateProvider>(_ => new Sesion(Task.FromResult(Identidad(vacio ? Guid.Empty : null))));
        var pagina = Render<AltaTenantPropietario>();
        pagina.FindAll("input").Should().BeEmpty();
        pagina.Find("[role=alert]").TextContent.Should().Contain("vuelve primero a tu organización");
    }

    [Fact]
    public void Mientras_se_resuelve_el_origen_no_adelanta_el_formulario_ni_el_aviso()
    {
        var pendiente = new TaskCompletionSource<AuthenticationState>(TaskCreationOptions.RunContinuationsAsynchronously);
        Services.AddScoped<AuthenticationStateProvider>(_ => new Sesion(pendiente.Task));
        var pagina = Render<AltaTenantPropietario>();
        pagina.FindAll("input, [role=alert]").Should().BeEmpty();
        pagina.FindAll("[aria-busy=true]").Should().NotBeEmpty();

        pendiente.SetResult(Identidad(_origen));
        pagina.WaitForAssertion(() => pagina.FindAll(".campo input").Should().HaveCount(5));
    }

    private async Task<IRenderedComponent<AltaTenantPropietario>> RellenarAsync()
    {
        var pagina = Render<AltaTenantPropietario>();
        string[] valores = ["Frío Sur", "Frío Sur SL", "b-1234567-4", "Ana Ruiz", "ana@ejemplo.test"];
        for (var indice = 0; indice < valores.Length; indice++)
        {
            var campo = pagina.FindAll(".campo input")[indice];
            await campo.InputAsync(new ChangeEventArgs { Value = valores[indice] });
            await campo.BlurAsync(new FocusEventArgs());
        }
        pagina.Find("button").HasAttribute("disabled").Should().BeTrue();
        await pagina.Find("input[type=checkbox]").ChangeAsync(new ChangeEventArgs { Value = true });
        pagina.Find("button").HasAttribute("disabled").Should().BeFalse();
        return pagina;
    }

    [Theory]
    [InlineData("es-ES", "no está ya dada de alta", "pendiente de registrar", "no conste en otra organización", "Ocultar")]
    [InlineData("ca-ES", "encara no està donada d’alta", "pendent de registrar", "no consti en cap altra organització", "Amaga")]
    public async Task Exige_confirmacion_y_entrega_una_sola_vez_el_enlace_con_el_registro_pendiente(
        string cultura, string confirmacion, string pendiente, string comprobacion, string ocultar)
    {
        var anterior = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
        try
        {
            var pagina = await RellenarAsync();
            pagina.Markup.Should().Contain("CIF o NIF").And.Contain("Primer Administrador");
            pagina.Find(".alta-confirmacion").TextContent.Should().Contain(confirmacion);
            await pagina.Find("button").ClickAsync(new MouseEventArgs());

            _mediador.Altas.Should().ContainSingle().Which.Should().Be(
                new CrearTenantPropietarioCommand("Frío Sur", "Frío Sur SL", "b-1234567-4", "ana@ejemplo.test", "Ana Ruiz"));
            pagina.Find(".alta-enlace").TextContent.Should().Be(
                $"https://cuentas.example/cuenta/restablecer-contrasena?userId={_mediador.Usuario}&code=activacion-prueba");
            pagina.Find(".alta-datos").TextContent.Should().Contain(pendiente).And.Contain(comprobacion)
                .And.Contain(cultura == "ca-ES"
                    ? "Només es mostra aquesta vegada. És d’un sol ús i caduca en 60 minuts."
                    : "Solo se muestra esta vez. Es de un solo uso y caduca en 60 minutos.")
                .And.Contain(cultura == "ca-ES" ? "Renovar l’activació del primer administrador" : "Renovar la activación del primer Administrador")
                .And.NotContain("¿Olvidaste tu contraseña?")
                .And.NotMatchRegex(@"\b(Tenant|Inbound|Outbound|TCE|TEC)\b");
            pagina.FindAll("a[href*='activacion-prueba']").Should().BeEmpty();
            Services.GetRequiredService<NavigationManager>().Uri.Should().NotContain("activacion-prueba");
            await pagina.FindAll("button").Single(b => b.TextContent.Trim() == ocultar).ClickAsync(new MouseEventArgs());
            pagina.Markup.Should().NotContain("activacion-prueba");
            pagina.FindAll("input, button").Should().BeEmpty();
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task Sin_base_publica_no_envia_el_comando()
    {
        Services.AddSingleton(SeguridadCuentaPruebas.Enlaces(null));
        var pagina = await RellenarAsync();
        await pagina.Find("button").ClickAsync(new MouseEventArgs());
        _mediador.Altas.Should().BeEmpty();
        pagina.Find("[role=alert]").TextContent.Should().Contain("No se ha creado nada");
    }

    [Fact]
    public async Task El_CIF_invalido_se_puede_corregir_sin_mostrar_detalles_internos()
    {
        _mediador.Respuesta = Task.FromException<Result<TenantPropietarioCreado>>(new FluentValidation.ValidationException(
            [new FluentValidation.Results.ValidationFailure(nameof(CrearTenantPropietarioCommand.Cif), "detalle interno")]));
        var pagina = await RellenarAsync();
        await pagina.Find("button").ClickAsync(new MouseEventArgs());
        pagina.Find("[role=alert]").TextContent.Should().Contain("dígito de control").And.NotContain("detalle interno");
        pagina.Find("button").HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public async Task El_rechazo_fuera_de_origen_se_traduce_al_catalan()
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ca-ES");
            _mediador.Respuesta = Task.FromResult(Result.Fallo<TenantPropietarioCreado>(ContextoAltaTenant.FueraDeOrigen));
            var pagina = await RellenarAsync();
            await pagina.Find("button").ClickAsync(new MouseEventArgs());
            pagina.Find("[role=alert]").TextContent.Should().Contain("Torna a la teva organització");
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    [Theory]
    [InlineData("AltaTenant.SinDobleFactor", "Activa la verificación en dos pasos")]
    [InlineData("AltaTenant.TotpNoVerificado", "Vuelve a iniciar sesión")]
    public async Task Un_rechazo_del_segundo_factor_permite_reintentar_sin_anunciar_un_alta_incierta(string codigo, string aviso)
    {
        _mediador.Respuesta = Task.FromResult(Result.Fallo<TenantPropietarioCreado>(Error.Crear(codigo, "detalle privado")));
        var pagina = await RellenarAsync();
        await pagina.Find("button").ClickAsync(new MouseEventArgs());
        pagina.Find("[role=alert]").TextContent.Should().Contain(aviso).And.NotContain("detalle privado");
        pagina.Find("button").HasAttribute("disabled").Should().BeFalse();
    }

    [Theory]
    [InlineData("AltaTenant.FueraDeOrigen", "Vuelve a tu organización", "equipo técnico")]
    [InlineData("TenantPropietario.PrimerAdministradorNoCreado", "Revisa el correo", "equipo técnico")]
    [InlineData("TenantPropietario.FalloTecnico", "Avisa al equipo técnico", "Revisa el correo")]
    public async Task El_rechazo_solo_sugiere_revisar_el_correo_si_es_la_causa(string codigo, string aviso, string descartado)
    {
        _mediador.Respuesta = Task.FromResult(Result.Fallo<TenantPropietarioCreado>(
            Error.Crear(codigo, "correo de otra organización")));
        var pagina = await RellenarAsync();
        await pagina.Find("button").ClickAsync(new MouseEventArgs());
        pagina.Find("[role=alert]").TextContent.Should().Contain("No se ha creado nada").And.Contain(aviso)
            .And.NotContain(descartado).And.NotContain("otra organización");
        pagina.Find("button").HasAttribute("disabled").Should().BeFalse();
    }

    [Theory]
    [InlineData("Contexto.SeleccionObsoleta")]
    [InlineData("Autorizacion.ComandoFueraDelRestablecimiento")]
    [InlineData("Autorizacion.ComandoFueraDeLaRevocacion")]
    [InlineData("Autorizacion.ComandoFueraDeLaConcesionAdministrador")]
    [InlineData("Autorizacion.ComandoFueraDelAjusteSegundoFactor")]
    [InlineData("Autorizacion.BreakGlassSinCaminoDeEscritura")]
    [InlineData("Autorizacion.SesionPrivilegiadaSoloLectura")]
    [InlineData("Autorizacion.ComandoFueraDelAprovisionamiento")]
    [InlineData("Autorizacion.SoloLectura")]
    [InlineData("Tenant.Suspendido")]
    [InlineData("Comercial.Suspendido")]
    [InlineData("Comercial.SoloLectura")]
    [InlineData("Autorizacion.OperacionQueYaNoAutoriza")]
    [InlineData("Autorizacion.ComandoFueraDelPapelInbound")]
    [InlineData("TenantPropietario.SinUsuario")]
    [InlineData("TenantPropietario.SinPermiso")]
    public async Task El_rechazo_por_permisos_o_sesion_permite_reintentar_sin_avisar_al_equipo_tecnico(string codigo)
    {
        _mediador.Respuesta = Task.FromResult(Result.Fallo<TenantPropietarioCreado>(Error.Crear(codigo, "detalle interno")));
        var pagina = await RellenarAsync();
        await pagina.Find("button").ClickAsync(new MouseEventArgs());
        pagina.Find("[role=alert]").TextContent.Should().Contain("Comprueba los permisos de tu sesión")
            .And.NotContain("equipo técnico").And.NotContain("detalle interno");
        pagina.Find("button").HasAttribute("disabled").Should().BeFalse();
    }

    [Theory]
    [InlineData("Desconocido")]
    [InlineData("Autorizacion.Desconocida")]
    [InlineData("Concurrencia.Conflicto")]
    public async Task Sin_certeza_del_resultado_no_afirma_que_el_alta_se_haya_revertido_ni_permite_repetirla(string codigo)
    {
        _mediador.Respuesta = Task.FromResult(Result.Fallo<TenantPropietarioCreado>(Error.Crear(codigo, "detalle interno")));
        var pagina = await RellenarAsync();
        await pagina.Find("button").ClickAsync(new MouseEventArgs());
        pagina.Find("[role=alert]").TextContent.Should().Contain("No sabemos si se completó")
            .And.NotContain("No se ha creado nada").And.NotContain("detalle interno");
        pagina.FindAll("input, button").Should().BeEmpty();
    }

    [Fact]
    public async Task Bloquea_el_segundo_envio_y_si_se_pierde_la_respuesta_no_afirma_que_haya_revertido()
    {
        var registro = new RegistroDeErrores();
        Services.AddSingleton<ILogger<AltaTenantPropietario>>(registro);
        var pendiente = new TaskCompletionSource<Result<TenantPropietarioCreado>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Respuesta = pendiente.Task;
        var pagina = await RellenarAsync();
        var envio = pagina.Find("button").ClickAsync(new MouseEventArgs());
        try
        {
            pagina.WaitForAssertion(() => pagina.Find("button").HasAttribute("disabled").Should().BeTrue());
            await pagina.InvokeAsync(() => pagina.FindComponent<Boton>().Instance.OnClick.InvokeAsync());
            _mediador.Altas.Should().ContainSingle();
        }
        finally
        {
            pendiente.SetException(new TimeoutException("detalle privado"));
            await envio;
        }
        pagina.Find("[role=alert]").TextContent.Should().Contain("No sabemos si se completó").And.NotContain("detalle privado");
        registro.Errores.Should().ContainSingle().Which.Should().Contain(nameof(TimeoutException))
            .And.NotContain("detalle privado").And.NotContain("ana@ejemplo.test").And.NotContain("Ana Ruiz");
        pagina.FindAll("input, button").Should().BeEmpty();
    }

    [Theory]
    [InlineData("es-ES", "Renovar la activación del primer Administrador", "Generar enlace nuevo", "Ocultar")]
    [InlineData("ca-ES", "Renovar l’activació del primer administrador", "Generar un enllaç nou", "Amaga")]
    public async Task Al_volver_puede_renovar_sin_repetir_el_alta_y_ocultar_el_enlace(
        string cultura, string renovar, string generar, string ocultar)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
            var pagina = Render<AltaTenantPropietario>();
            Task Pulsar(string texto) => pagina.FindAll("button").Single(b => b.TextContent.Trim() == texto)
                .ClickAsync(new MouseEventArgs());
            await Pulsar(renovar);
            pagina.Find("button").HasAttribute("disabled").Should().BeTrue();
            var campos = pagina.FindAll(".campo input");
            campos.Should().HaveCount(2);
            await campos[0].InputAsync(new ChangeEventArgs { Value = "Frío Sur" });
            await campos[0].BlurAsync(new FocusEventArgs());
            await campos[1].InputAsync(new ChangeEventArgs { Value = "ana@ejemplo.test" });
            await campos[1].BlurAsync(new FocusEventArgs());
            await Pulsar(generar);
            pagina.Find("[role=alert]").TextContent.Should().NotContain("detalle privado");
            pagina.FindAll(".alta-enlace").Should().BeEmpty();
            _mediador.RechazoRenovacion = ContextoAltaTenant.TotpNoVerificado;
            await Pulsar(generar);
            pagina.Find("[role=alert]").TextContent.Should().Contain(cultura == "ca-ES"
                ? "Torna a iniciar la sessió" : "Vuelve a iniciar sesión");
            pagina.FindAll(".alta-enlace").Should().BeEmpty();
            _mediador.AutorizaEmision = true;
            await Pulsar(generar);
            _mediador.Altas.Should().BeEmpty();
            _mediador.Renovacion.Should().Be(GenerarActivacionUsuarioCommand.DesdePlataforma("Frío Sur", "ana@ejemplo.test"));
            pagina.Find(".alta-enlace").TextContent.Should().Be(
                $"https://cuentas.example/cuenta/restablecer-contrasena?userId={_mediador.Usuario}&code=nuevo-prueba");
            pagina.Find(".alta-datos").TextContent.Should().Contain("ana@ejemplo.test")
                .And.Contain(cultura == "ca-ES"
                    ? "Només es mostra aquesta vegada. És d’un sol ús i caduca en 60 minuts."
                    : "Solo se muestra esta vez. Es de un solo uso y caduca en 60 minutos.");
            await Pulsar(ocultar);
            pagina.Markup.Should().NotContain("nuevo-prueba");
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    private sealed class RegistroDeErrores : ILogger<AltaTenantPropietario>
    {
        public List<string> Errores { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error) Errores.Add(formatter(state, exception) + exception);
        }
    }

    private sealed class Mediador : IMediator
    {
        public Guid Usuario { get; } = Guid.NewGuid();
        public bool Global { get; set; } = true;
        public CapacidadPrivilegio? Capacidad { get; set; }
        public bool Simulado { get; set; }
        public List<CrearTenantPropietarioCommand> Altas { get; } = [];
        public GenerarActivacionUsuarioCommand? Renovacion { get; private set; }
        public Error RechazoRenovacion { get; set; } = Error.Crear("Prueba.Rechazada", "detalle privado");
        public bool AutorizaEmision { get; set; }
        public Task<Result<TenantPropietarioCreado>>? Respuesta { get; set; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is EsAdministradorPlataformaQuery { LecturaVigente: true })
                return (TResponse)(object)Global;
            if (request is ObtenerIdentidadPlataformaQuery)
                return (TResponse)(object)new IdentidadPlataformaDto(Guid.NewGuid(), Simulado ? Guid.NewGuid() : null,
                    Capacidad is null ? TipoViaAcceso.Normal : TipoViaAcceso.SesionPrivilegiada, null, Capacidad);
            if (request is GenerarActivacionUsuarioCommand renovacion)
            {
                Renovacion = renovacion;
                return (TResponse)(object)(AutorizaEmision
                    ? Result.Exito(new ActivacionEmitida("nuevo-prueba", Guid.NewGuid(), Guid.NewGuid()) { UsuarioInicialId = Usuario })
                    : Result.Fallo<ActivacionEmitida>(RechazoRenovacion));
            }
            if (request is not CrearTenantPropietarioCommand alta)
                throw new NotSupportedException();
            Altas.Add(alta);
            return (TResponse)(object)(Respuesta is null
                ? Result.Exito(new TenantPropietarioCreado(Guid.NewGuid(), Usuario, "activacion-prueba"))
                : await Respuesta);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest
            => throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
}
