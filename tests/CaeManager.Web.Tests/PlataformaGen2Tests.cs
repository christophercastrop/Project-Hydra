using AngleSharp.Dom;
using Bunit;
using Bunit.TestDoubles;
using CaeManager.Application.Inbound.CredencialesAcceso.Commands.RotarClaveFirmaCredenciales;
using CaeManager.Application.Plataforma.Commands.AutoConcederPrivilegio;
using CaeManager.Application.Plataforma.Commands.CambiarSegundoFactorDelTenantPorPlataforma;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Queries.EsAdministradorPlataforma;
using CaeManager.Application.Plataforma.Queries.ObtenerAjusteSegundoFactorPorPlataforma;
using CaeManager.Application.Plataforma.Queries.ObtenerIdentidadPlataforma;
using CaeManager.Application.Plataforma.Queries.PuedeInicializarPlataforma;
using CaeManager.Application.Usuarios;
using CaeManager.Application.Usuarios.Commands.RestablecerSegundoFactor;
using CaeManager.Application.Usuarios.Queries.ObtenerRestablecimientoPorSoporte;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plataforma;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Plataforma.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using System.Reflection;

namespace CaeManager.Web.Tests;

public class PlataformaGen2Tests : BunitContext
{
    private sealed class AntiforgeryFalso : AntiforgeryStateProvider
    {
        public override AntiforgeryRequestToken? GetAntiforgeryToken()
            => new("prueba-antiforgery", "__RequestVerificationToken");
    }

    private sealed class MediatorRegistrador(
        Func<object, object> responder, RestablecimientoPorSoporteDto? restablecimiento = null, bool global = false,
        AjusteSegundoFactorPorPlataformaDto? ajuste = null) : IMediator
    {
        public List<object> Enviados { get; } = [];
        public List<CancellationToken> TokensDeConsulta { get; } = [];
        public List<CancellationToken> TokensDeIdentidad { get; } = [];

        public Task<TResponse> Send<TResponse>(
            IRequest<TResponse> request,
            CancellationToken cancellationToken = default)
        {
            Enviados.Add(request);
            if (request is EsAdministradorPlataformaQuery)
                return Task.FromResult((TResponse)(object)global);
            if (request is PuedeInicializarPlataformaQuery)
            {
                TokensDeConsulta.Add(cancellationToken);
            }
            if (request is ObtenerIdentidadPlataformaQuery)
            {
                TokensDeIdentidad.Add(cancellationToken);
            }
            // Fuera de una Sesión Privilegiada con la capacidad la consulta devuelve
            // null: es el caso por defecto de todos los tests de esta clase.
            if (request is ObtenerRestablecimientoPorSoporteQuery)
            {
                return Task.FromResult((TResponse)(object?)restablecimiento!);
            }
            // Lo mismo para el ajuste del segundo factor por plataforma: null fuera de una
            // Sesión Privilegiada con la capacidad AjusteSegundoFactorTenant.
            if (request is ObtenerAjusteSegundoFactorPorPlataformaQuery)
            {
                return Task.FromResult((TResponse)(object?)ajuste!);
            }
            var respuesta = responder(request);
            return respuesta is Task<TResponse> tarea ? tarea : Task.FromResult((TResponse)respuesta);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default)
            where TRequest : IRequest
        {
            Enviados.Add(request!);
            return Task.CompletedTask;
        }

        public Task<object?> Send(object request, CancellationToken cancellationToken = default)
        {
            Enviados.Add(request);
            return Task.FromResult<object?>(null);
        }

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(
            IStreamRequest<TResponse> request,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(
            object request,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification
            => Task.CompletedTask;
    }

    public PlataformaGen2Tests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        AddAuthorization().SetAuthorized("raiz@ejemplo.test");
        Services.AddScoped<AntiforgeryStateProvider, AntiforgeryFalso>();
        Services.AddScoped<CaeManager.Web.Features.Plataforma.IRotacionFirmaCarnes,
            CaeManager.Web.Features.Inbound.RotacionFirmaCarnes>();
    }

    private (IRenderedComponent<Plataforma> Cut, MediatorRegistrador Mediator) Renderizar(
        Func<object, object> responder, RestablecimientoPorSoporteDto? restablecimiento = null,
        AjusteSegundoFactorPorPlataformaDto? ajuste = null)
    {
        var mediator = new MediatorRegistrador(responder, restablecimiento, ajuste: ajuste);
        Services.AddScoped<IMediator>(_ => mediator);
        return (Render<Plataforma>(), mediator);
    }

    private static Task CargarDirectamente(Plataforma instancia)
        => (Task)typeof(Plataforma).GetMethod("CargarAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(instancia, null)!;

    private static long LeerGeneracion(Plataforma instancia)
        => (long)typeof(Plataforma).GetField("_generacion", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instancia)!;

    private static readonly IdentidadPlataformaDto IdentidadNormal = new(
        Guid.Parse("11111111-1111-1111-1111-111111111111"), null,
        TipoViaAcceso.Normal, null, null);

    [Theory]
    [InlineData(CapacidadPrivilegio.Aprovisionamiento, false, 1)]
    [InlineData(CapacidadPrivilegio.Aprovisionamiento, true, 0)]
    [InlineData(CapacidadPrivilegio.SoporteLectura, false, 0)]
    public void La_acreditacion_solo_se_ofrece_junto_al_alta_de_Valida_en_aprovisionamiento_sin_impersonacion(
        CapacidadPrivilegio capacidad, bool impersonacion, int enlaces)
    {
        ComponentFactories.AddStub<CaeManager.Web.Features.EncargoDeAdministracion.EncargoAdministracionPanel>();
        var (cut, _) = Renderizar(peticion => peticion switch
        {
            PuedeInicializarPlataformaQuery => false,
            ObtenerIdentidadPlataformaQuery => new IdentidadPlataformaDto(Guid.NewGuid(),
                impersonacion ? Guid.NewGuid() : null, TipoViaAcceso.SesionPrivilegiada, Guid.NewGuid(), capacidad),
            _ => throw new NotSupportedException()
        });

        cut.FindAll("a[href='/plataforma/inbound/alta-tenant-tce']").Should().HaveCount(enlaces);
        cut.FindAll("a[href='/plataforma/inbound/acreditar-tenant-tec']").Should().HaveCount(enlaces);
        cut.FindAll("a[href='/plataforma/conceder-aprovisionamiento']").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_boton_de_cierre_solo_aparece_para_el_actor_de_la_concesion(bool esSuya)
    {
        var usuario = Guid.NewGuid();
        var sesion = Guid.NewGuid();
        var mediator = new MediatorRegistrador(peticion => peticion switch
        {
            PuedeInicializarPlataformaQuery => false,
            ObtenerIdentidadPlataformaQuery => new IdentidadPlataformaDto(usuario, null, TipoViaAcceso.Normal, null, null),
            CaeManager.Application.Plataforma.Queries.ObtenerSesionPrivilegiadaPorId.ObtenerSesionPrivilegiadaPorIdQuery =>
                new CaeManager.Application.Plataforma.Queries.ObtenerSesionPrivilegiadaPorId.SesionPrivilegiadaDetalleDto(
                    sesion, Guid.NewGuid(), CapacidadPrivilegio.SoporteLectura, "Incidencia", null,
                    DateTime.UtcNow, DateTime.UtcNow.AddHours(1), esSuya ? usuario : Guid.NewGuid()),
            _ => throw new NotSupportedException()
        });
        Services.AddScoped<IMediator>(_ => mediator);
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/configuracion/plataforma?sesionParaCerrar={sesion}");
        var cut = Render<Plataforma>();
        await cut.InvokeAsync(() => CargarDirectamente(cut.Instance));

        cut.Markup.Should().Contain("Incidencia",
            "control: el detalle de la sesión se pinta en los dos casos; solo cambia el formulario");
        cut.FindAll("form[action='/cuenta/soporte/cerrar']").Count.Should().Be(esSuya ? 1 : 0);

        // Sin prerender (R-01) el token sale del proveedor del circuito: el formulario de cierre debe llevarlo.
        if (esSuya)
        {
            cut.Find("form[action='/cuenta/soporte/cerrar'] input[name=__RequestVerificationToken]")
                .GetAttribute("value").Should().Be("prueba-antiforgery",
                    "el POST de cierre exige el token antifalsificación del proveedor");
        }
    }

    [Theory]
    [InlineData(true, null, false, 1)]
    [InlineData(false, null, false, 0)]
    [InlineData(true, CapacidadPrivilegio.SoporteLectura, false, 0)]
    [InlineData(true, null, true, 0)]
    [InlineData(true, CapacidadPrivilegio.Impersonacion, true, 0)]
    public void Solo_se_enlaza_el_alta_con_concesion_global_sin_capacidad_activa_ni_usuario_simulado(
        bool global, CapacidadPrivilegio? capacidad, bool simulado, int enlaces)
    {
        var identidad = IdentidadNormal with { UsuarioSimuladoId = simulado ? Guid.NewGuid() : null, CapacidadActiva = capacidad };
        var mediator = new MediatorRegistrador(peticion => peticion switch
        {
            PuedeInicializarPlataformaQuery => false,
            ObtenerIdentidadPlataformaQuery => identidad,
            _ => throw new NotSupportedException()
        }, global: global);
        Services.AddScoped<IMediator>(_ => mediator);
        var cut = Render<Plataforma>();
        cut.FindAll("a[href='/plataforma/alta-organizacion']").Should().HaveCount(enlaces);
        cut.FindAll("#rotacion-carnes").Should().HaveCount(enlaces);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_rotacion_exige_motivo_y_confirmacion_y_envia_la_modalidad_elegida(bool emergencia)
    {
        var mediator = new MediatorRegistrador(peticion => peticion switch
        {
            PuedeInicializarPlataformaQuery => false,
            ObtenerIdentidadPlataformaQuery => IdentidadNormal,
            RotarClaveFirmaCredencialesCommand => Result.Exito(),
            _ => throw new NotSupportedException()
        }, global: true);
        Services.AddScoped<IMediator>(_ => mediator);
        var cut = Render<Plataforma>();
        const string zona = "section[aria-labelledby='rotacion-carnes'] ";
        cut.FindAll(zona + "button")[emergencia ? 1 : 0].Click();
        cut.FindAll(zona + "button").Last().HasAttribute("disabled").Should().BeTrue();
        await cut.Find(zona + "input").InputAsync(new ChangeEventArgs { Value = "  Simulacro  " });
        mediator.Enviados.OfType<RotarClaveFirmaCredencialesCommand>().Should().BeEmpty();
        await cut.FindAll(zona + "button").Last().ClickAsync(new MouseEventArgs());
        mediator.Enviados.OfType<RotarClaveFirmaCredencialesCommand>().Should().Equal(
            new RotarClaveFirmaCredencialesCommand(emergencia, "Simulacro"));
        cut.Find(zona + "[role=status]").TextContent.Should().Contain(emergencia ? "descargar" : "conservan");
    }

    [Fact]
    public async Task Una_respuesta_perdida_no_permite_repetir_la_emergencia_a_ciegas()
    {
        var mediator = new MediatorRegistrador(peticion => peticion switch
        {
            PuedeInicializarPlataformaQuery => false,
            ObtenerIdentidadPlataformaQuery => IdentidadNormal,
            RotarClaveFirmaCredencialesCommand => throw new TimeoutException(),
            _ => throw new NotSupportedException()
        }, global: true);
        Services.AddScoped<IMediator>(_ => mediator);
        var cut = Render<Plataforma>();
        const string zona = "section[aria-labelledby='rotacion-carnes'] ";
        cut.FindAll(zona + "button").Last().Click();
        await cut.Find(zona + "input").InputAsync(new ChangeEventArgs { Value = "Simulacro" });
        await cut.FindAll(zona + "button").Last().ClickAsync(new MouseEventArgs());
        mediator.Enviados.OfType<RotarClaveFirmaCredencialesCommand>().Should().ContainSingle();
        cut.Find(zona + "[role=alert]").TextContent.Should().Contain("auditoría");
        cut.FindAll(zona + "button").Should().BeEmpty();
    }

    [Fact]
    public void La_puerta_disponible_explica_el_acto_y_ofrece_solo_las_dos_rutas_globales_dibujadas()
    {
        var (cut, _) = Renderizar(peticion => peticion switch
        {
            PuedeInicializarPlataformaQuery => true,
            ObtenerIdentidadPlataformaQuery => IdentidadNormal,
            _ => throw new NotSupportedException()
        });

        cut.Find("#acto-fundacional").TextContent.Should().Be("Acto fundacional");
        cut.FindAll("a[href='/plataforma/conceder-aprovisionamiento']").Should().ContainSingle();
        cut.Find(".administracion-global-tarjeta").TextContent.Should().Contain("no permite concederla a otra persona");
        var rutas = cut.FindAll(".administracion-global-enlaces a").ToList();
        rutas.Should().HaveCount(2, "control positivo: hay enlaces globales que observar");
        rutas.Select(ruta => ruta.GetAttribute("href")).Should().OnlyContain(href => href == "/delegaciones" || href == "/configuracion/comercial");
        rutas.Select(ruta => ruta.TextContent.Trim()).Should()
            .Contain(texto => texto.StartsWith("Organizaciones externas")).And
            .Contain(texto => texto.StartsWith("Estado comercial"));
    }

    [Fact]
    public async Task Inicializar_exige_confirmacion_explicita_y_solo_entonces_despacha_el_comando_fundacional()
    {
        var (cut, mediator) = Renderizar(peticion => peticion switch
        {
            PuedeInicializarPlataformaQuery => true,
            AutoConcederPrivilegioCommand => Result.Exito(Guid.NewGuid()),
            ObtenerIdentidadPlataformaQuery => IdentidadNormal,
            _ => throw new NotSupportedException()
        });

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Inicializar administración global").ClickAsync(new MouseEventArgs());
        mediator.Enviados.OfType<AutoConcederPrivilegioCommand>().Should().BeEmpty("abrir la confirmación no escribe nada");
        cut.FindAll("[role=dialog]").Should().ContainSingle();
        cut.Find("[role=dialog]").TextContent.Should().Contain("vigencia indefinida");

        var primario = cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Sí, inicializar");
        primario.HasAttribute("disabled").Should().BeTrue();
        primario.GetAttribute("title").Should().NotBeNullOrWhiteSpace();

        await cut.Find(".administracion-global-confirmacion input").ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Sí, inicializar").ClickAsync(new MouseEventArgs());

        var comando = mediator.Enviados.OfType<AutoConcederPrivilegioCommand>().Should().ContainSingle().Subject;
        comando.Capacidad.Should().Be(CapacidadPrivilegio.AdminPlataforma);
        comando.DiasDeVigencia.Should().Be(1);
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        cut.Find(".administracion-global-estado-consumido").TextContent.Should().Contain("No hay nada que inicializar aquí");
    }

    [Fact]
    public async Task Cerrar_la_confirmacion_con_cambios_pide_descartar()
    {
        var (cut, _) = Renderizar(peticion => peticion switch
        {
            PuedeInicializarPlataformaQuery => true,
            ObtenerIdentidadPlataformaQuery => IdentidadNormal,
            _ => throw new NotSupportedException()
        });
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Inicializar administración global").ClickAsync(new MouseEventArgs());
        await cut.Find(".administracion-global-confirmacion input").ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Cancelar").ClickAsync(new MouseEventArgs());
        cut.Markup.Should().Contain("Descartar cambios");
        cut.Find(".administracion-global-confirmacion input").HasAttribute("checked").Should().BeTrue();
    }

    [Fact]
    public async Task Un_fallo_del_comando_se_muestra_y_deja_la_confirmacion_abierta_para_reintentar()
    {
        var (cut, mediator) = Renderizar(peticion => peticion switch
        {
            PuedeInicializarPlataformaQuery => true,
            AutoConcederPrivilegioCommand => Result.Fallo<Guid>(Error.Crear("ConcesionPrivilegio.SinDobleFactor", "Activa la autenticación en dos pasos.")),
            ObtenerIdentidadPlataformaQuery => IdentidadNormal,
            _ => throw new NotSupportedException()
        });

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Inicializar administración global").ClickAsync(new MouseEventArgs());
        await cut.Find(".administracion-global-confirmacion input").ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Sí, inicializar").ClickAsync(new MouseEventArgs());

        mediator.Enviados.OfType<AutoConcederPrivilegioCommand>().Should().ContainSingle();
        cut.FindAll("[role=dialog]").Should().ContainSingle("el desenlace fallido no se trata como éxito");
        cut.Find(".administracion-global-error-comando").TextContent.Should().Contain("Activa la autenticación en dos pasos.");
        cut.Find("[role=dialog]").TextContent.Should().Contain("Activa la autenticación en dos pasos.", "el error se ve dentro del Modal, no detrás de la superposición");
        cut.FindAll(".boton-espera-check").Should().BeEmpty("un comando fallido no enseña el «Hecho» de éxito");
    }

    [Fact]
    public async Task La_guarda_del_panel_ignora_un_segundo_confirmar_mientras_el_primero_esta_en_vuelo()
    {
        var pendiente = new TaskCompletionSource<Result<Guid>>();
        var (cut, mediator) = Renderizar(peticion => peticion switch
        {
            PuedeInicializarPlataformaQuery => true,
            AutoConcederPrivilegioCommand => pendiente.Task,
            ObtenerIdentidadPlataformaQuery => IdentidadNormal,
            _ => throw new NotSupportedException()
        });

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Inicializar administración global").ClickAsync(new MouseEventArgs());
        await cut.Find(".administracion-global-confirmacion input").ChangeAsync(new ChangeEventArgs { Value = true });
        var confirmar = cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Sí, inicializar");
        var primero = confirmar.ClickAsync(new MouseEventArgs());
        var segundo = confirmar.ClickAsync(new MouseEventArgs());

        mediator.Enviados.OfType<AutoConcederPrivilegioCommand>().Should().ContainSingle("control positivo: el primer clic llegó al panel");
        await cut.InvokeAsync(() => pendiente.SetResult(Result.Exito(Guid.NewGuid())));
        await primero.WaitAsync(TimeSpan.FromSeconds(10));
        await segundo.WaitAsync(TimeSpan.FromSeconds(10));
        mediator.Enviados.OfType<AutoConcederPrivilegioCommand>().Should().ContainSingle("la segunda entrada no llega al comando: la corta la guarda del kit y, tras ella, la del panel");
    }

    [Fact]
    public async Task Un_error_de_descubrimiento_no_afirma_un_estado_y_reintentar_vuelve_a_consultar()
    {
        var intentos = 0;
        var (cut, mediator) = Renderizar(peticion => peticion switch
        {
            PuedeInicializarPlataformaQuery when intentos++ == 0 => throw new InvalidOperationException("fallo simulado"),
            PuedeInicializarPlataformaQuery => true,
            ObtenerIdentidadPlataformaQuery => IdentidadNormal,
            _ => throw new NotSupportedException()
        });

        cut.Find("[role=alert]").TextContent.Should().Contain("No pudimos comprobar el estado");
        cut.Find("[role=alert] span").TextContent.Should().Be("No se pudo comprobar el estado. No se ha ejecutado ninguna acción.");
        cut.Markup.Should().NotContain("La administración global todavía no está inicializada");
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Reintentar").ClickAsync(new MouseEventArgs());

        mediator.Enviados.OfType<PuedeInicializarPlataformaQuery>().Should().HaveCount(2, "control positivo: la segunda consulta fue observable");
        cut.Find(".administracion-global-tarjeta").TextContent.Should().Contain("todavía no está inicializada");
    }

    [Fact]
    public async Task Una_carga_antigua_cancelada_no_sobrescribe_el_resultado_de_la_carga_nueva()
    {
        var primera = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var segunda = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var consultas = 0;
        var (cut, mediator) = Renderizar(peticion => peticion switch
        {
            PuedeInicializarPlataformaQuery => ++consultas switch { 1 => true, 2 => primera.Task, _ => segunda.Task },
            ObtenerIdentidadPlataformaQuery => IdentidadNormal,
            _ => throw new NotSupportedException()
        });

        var cargaAntigua = CargarDirectamente(cut.Instance);
        var cargaNueva = CargarDirectamente(cut.Instance);
        mediator.TokensDeConsulta.Should().HaveCount(3, "control positivo: la carga inicial y las dos cargas solapadas recibieron token observable");
        mediator.TokensDeConsulta[1].IsCancellationRequested.Should().BeTrue("la carga nueva cancela el ciclo antiguo");
        mediator.TokensDeIdentidad.Should().HaveCount(3, "control positivo: cada ciclo también consultó la identidad");
        mediator.TokensDeIdentidad[1].IsCancellationRequested.Should().BeTrue("la carga nueva cancela la consulta de identidad antigua");
        await cut.InvokeAsync(() => segunda.SetResult(false));
        await cargaNueva.WaitAsync(TimeSpan.FromSeconds(10));
        await cut.InvokeAsync(() => primera.SetResult(true));
        await cargaAntigua.WaitAsync(TimeSpan.FromSeconds(10));
        cut.Render();

        cut.FindAll(".administracion-global-estado-consumido").Should().ContainSingle("el resultado nuevo dejó una superficie observable");
        cut.Markup.Should().NotContain("todavía no está inicializada");
    }

    [Fact]
    public async Task Dispose_invalida_la_carga_y_cancela_su_token()
    {
        var pendiente = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (cut, mediator) = Renderizar(peticion => peticion switch
        {
            PuedeInicializarPlataformaQuery => pendiente.Task,
            ObtenerIdentidadPlataformaQuery => IdentidadNormal,
            _ => throw new NotSupportedException()
        });

        mediator.TokensDeConsulta.Should().ContainSingle("control positivo: la carga inicial recibió un token");
        var token = mediator.TokensDeConsulta.Single();
        var instancia = cut.Instance;
        var generacionAnterior = LeerGeneracion(instancia);
        instancia.Dispose();

        token.IsCancellationRequested.Should().BeTrue();
        LeerGeneracion(instancia).Should().BeGreaterThan(generacionAnterior, "Dispose invalida los desenlaces de este ciclo");
        pendiente.SetResult(true);
        await pendiente.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task El_resultado_de_un_comando_de_un_ciclo_anterior_no_modifica_el_modal_actual()
    {
        var pendiente = new TaskCompletionSource<Result<Guid>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (cut, mediator) = Renderizar(peticion => peticion switch
        {
            PuedeInicializarPlataformaQuery => true,
            AutoConcederPrivilegioCommand => pendiente.Task,
            ObtenerIdentidadPlataformaQuery => IdentidadNormal,
            _ => throw new NotSupportedException()
        });

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Inicializar administración global").ClickAsync(new MouseEventArgs());
        await cut.Find(".administracion-global-confirmacion input").ChangeAsync(new ChangeEventArgs { Value = true });
        var confirmar = cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Sí, inicializar");
        var comandoEnVuelo = confirmar.ClickAsync(new MouseEventArgs());
        mediator.Enviados.OfType<AutoConcederPrivilegioCommand>().Should().ContainSingle("control positivo: el comando comenzó antes del cambio de ciclo");

        await CargarDirectamente(cut.Instance).WaitAsync(TimeSpan.FromSeconds(10));
        await cut.InvokeAsync(() => pendiente.SetResult(Result.Exito(Guid.NewGuid())));
        await comandoEnVuelo.WaitAsync(TimeSpan.FromSeconds(10));
        cut.Render();

        cut.FindAll("[role=dialog]").Should().ContainSingle("el desenlace tardío no cerró el modal del ciclo nuevo");
        cut.Find(".administracion-global-tarjeta").TextContent.Should().Contain("todavía no está inicializada");
        cut.FindAll("[role=dialog] button")
            .Single(b => b.TextContent.Trim() == "Cancelar")
            .GetAttribute("disabled")
            .Should()
            .NotBeNull("el desenlace tardío no liberó la operación del ciclo anterior");
    }

    [Fact]
    public void La_identidad_muestra_actor_y_simulado_en_campos_distintos_sin_convertir_la_via_en_autoridad()
    {
        var actorReal = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var usuarioSimulado = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var sesionId = Guid.Parse("44444444-4444-4444-4444-444444444444");
        var identidad = new IdentidadPlataformaDto(
            actorReal, usuarioSimulado, TipoViaAcceso.SesionPrivilegiada,
            sesionId, CapacidadPrivilegio.Impersonacion);
        var (cut, mediator) = Renderizar(peticion => peticion switch
        {
            PuedeInicializarPlataformaQuery => false,
            ObtenerIdentidadPlataformaQuery => identidad,
            _ => throw new NotSupportedException()
        });

        mediator.Enviados.OfType<ObtenerIdentidadPlataformaQuery>()
            .Should().ContainSingle("control positivo: la pantalla solicitó el contexto de identidad");
        var campos = cut.FindAll(".administracion-global-identidad div").ToList();
        campos.Should().HaveCount(4, "control positivo: se renderizaron los cuatro campos de identidad");
        var campoActor = campos.Single(campo => campo.TextContent.Contains("Actor real"));
        var campoSimulado = campos.Single(campo => campo.TextContent.Contains("Usuario simulado"));
        campoActor.TextContent.Should().Contain(actorReal.ToString());
        campoActor.TextContent.Should().NotContain(usuarioSimulado.ToString());
        campoSimulado.TextContent.Should().Contain(usuarioSimulado.ToString());
        campoSimulado.TextContent.Should().NotContain(actorReal.ToString());
        campos.Select(campo => campo.TextContent).Should().Contain(texto => texto.Contains("Sesión privilegiada"));
        campos.Select(campo => campo.TextContent).Should().Contain(texto => texto.Contains("Impersonacion"));
        cut.Find(".administracion-global-identidad").TextContent
            .Should().Contain("última sesión privilegiada resuelta; no decide autorizaciones");
        var aviso = cut.Find(".administracion-global-aviso-impersonacion").TextContent;
        aviso.Should().Contain("El actor real se conserva en auditoría.");
        aviso.Should().Contain("todavía no habilita autorización como ese usuario.");
        aviso.Should().NotContain("La autorización se evalúa con el contexto del usuario simulado");
    }

    private static readonly AdministradorUnicoActivo AdministradorUnico = new(
        Guid.Parse("55555555-5555-5555-5555-555555555555"), "Ana Administradora", "ana@ejemplo.test", true);

    private const string BotonRestablecer = "Restablecer la verificación en dos pasos";

    private static object ResponderBase(object peticion, Func<object, object?>? extra = null) =>
        extra?.Invoke(peticion) ?? peticion switch
        {
            PuedeInicializarPlataformaQuery => false,
            ObtenerIdentidadPlataformaQuery => IdentidadNormal,
            _ => throw new NotSupportedException()
        };

    [Fact]
    public async Task Si_el_segundo_factor_ya_cambio_conserva_el_motivo_y_no_repite_la_confirmacion()
    {
        var (cut, mediator) = Renderizar(
            peticion => ResponderBase(peticion, p => p is CambiarSegundoFactorDelTenantPorPlataformaCommand
                ? Result.Fallo(Error.Crear("SeguridadAcceso.SinCambios", "Ya se ha cambiado.")) : null),
            ajuste: new(false));
        await cut.Find("[aria-labelledby=ajuste-segundo-factor] button").ClickAsync(new MouseEventArgs());
        const string motivo = "Petición 372";
        await cut.Find("[role=dialog] input").InputAsync(new ChangeEventArgs { Value = motivo });
        IElement Confirmar() => cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Confirmar el cambio");
        await Confirmar().ClickAsync(new MouseEventArgs());

        mediator.Enviados.OfType<CambiarSegundoFactorDelTenantPorPlataformaCommand>()
            .Should().ContainSingle().Which.Should().Be(new CambiarSegundoFactorDelTenantPorPlataformaCommand(true, motivo));
        cut.Find("[role=dialog]").TextContent.Should().Contain("Ya se ha cambiado.");
        cut.FindComponent<CampoTexto>().Instance.Valor.Should().Be(motivo);
        Confirmar().HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public void Sin_sesion_con_la_capacidad_la_seccion_de_restablecimiento_no_existe()
    {
        var (cut, mediator) = Renderizar(peticion => ResponderBase(peticion));

        mediator.Enviados.OfType<ObtenerRestablecimientoPorSoporteQuery>()
            .Should().ContainSingle("control positivo: la pantalla preguntó por el restablecimiento");
        cut.FindAll("#restablecer-segundo-factor").Should().BeEmpty();
    }

    [Fact]
    public async Task Restablecer_muestra_a_quien_exige_confirmacion_y_solo_entonces_envia_el_comando()
    {
        var (cut, mediator) = Renderizar(
            peticion => ResponderBase(peticion, p => p is RestablecerSegundoFactorCommand ? Result.Exito() : null),
            new RestablecimientoPorSoporteDto(AdministradorUnico));

        var seccion = cut.Find("[aria-labelledby=restablecer-segundo-factor]");
        seccion.TextContent.Should().Contain("Ana Administradora").And.Contain("ana@ejemplo.test").And.Contain("Activa");

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == BotonRestablecer).ClickAsync(new MouseEventArgs());
        mediator.Enviados.OfType<RestablecerSegundoFactorCommand>().Should().BeEmpty("abrir la confirmación no escribe nada");
        cut.Find("[role=dialog]").TextContent.Should().Contain("Ana Administradora");

        await cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Sí, restablecer")
            .ClickAsync(new MouseEventArgs());

        mediator.Enviados.OfType<RestablecerSegundoFactorCommand>().Should().ContainSingle()
            .Which.UsuarioId.Should().Be(AdministradorUnico.UsuarioId);
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        cut.Find("[aria-labelledby=restablecer-segundo-factor]").TextContent
            .Should().Contain("Verificación en dos pasos restablecida.");
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Trim() == BotonRestablecer);
    }

    [Fact]
    public async Task Cancelar_la_confirmacion_no_envia_el_comando()
    {
        var (cut, mediator) = Renderizar(
            peticion => ResponderBase(peticion),
            new RestablecimientoPorSoporteDto(AdministradorUnico));

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == BotonRestablecer).ClickAsync(new MouseEventArgs());
        await cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Cancelar")
            .ClickAsync(new MouseEventArgs());

        cut.FindAll("[role=dialog]").Should().BeEmpty();
        mediator.Enviados.OfType<RestablecerSegundoFactorCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Una_negativa_del_comando_se_muestra_y_no_se_afirma_el_restablecimiento()
    {
        var (cut, mediator) = Renderizar(
            peticion => ResponderBase(peticion, p => p is RestablecerSegundoFactorCommand
                ? Result.Fallo(Error.Crear(
                    "SegundoFactor.RestablecimientoPorSoporteDenegado",
                    "La base de datos no autorizó el restablecimiento (sesion_no_autorizada)."))
                : null),
            new RestablecimientoPorSoporteDto(AdministradorUnico));

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == BotonRestablecer).ClickAsync(new MouseEventArgs());
        await cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Sí, restablecer")
            .ClickAsync(new MouseEventArgs());

        mediator.Enviados.OfType<RestablecerSegundoFactorCommand>().Should().ContainSingle();
        cut.FindAll("[role=dialog]").Should().ContainSingle("la negativa no se trata como éxito");
        cut.Find("[role=dialog] .administracion-global-error-comando").TextContent.Should().Contain("sesion_no_autorizada");
        cut.Find("[aria-labelledby=restablecer-segundo-factor]").TextContent
            .Should().NotContain("Verificación en dos pasos restablecida.");
    }

    [Fact]
    public void Sin_Administrador_unico_la_seccion_lo_explica_y_no_ofrece_el_boton()
    {
        var (cut, _) = Renderizar(peticion => ResponderBase(peticion), new RestablecimientoPorSoporteDto(null));

        cut.Find("[aria-labelledby=restablecer-segundo-factor]").TextContent
            .Should().Contain("no tiene un único Administrador activo");
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Trim() == BotonRestablecer);
    }

    [Fact]
    public void Sin_segundo_factor_activo_no_hay_nada_que_restablecer()
    {
        var (cut, _) = Renderizar(
            peticion => ResponderBase(peticion),
            new RestablecimientoPorSoporteDto(AdministradorUnico with { DosFactoresActivo = false }));

        cut.Find("[aria-labelledby=restablecer-segundo-factor]").TextContent.Should().Contain("no hay nada que restablecer");
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Trim() == BotonRestablecer);
    }
}
