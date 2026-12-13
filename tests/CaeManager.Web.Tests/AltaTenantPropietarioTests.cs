using System.Globalization;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Plataforma.Queries.ObtenerIdentidadPlataforma;
using CaeManager.Application.Tenants.Commands.CrearTenantPropietario;
using CaeManager.Application.Tenants.Queries.EsAdministradorPlataforma;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plataforma;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Plataforma.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public class AltaTenantPropietarioTests : BunitContext
{
    private readonly Mediador _mediador = new();

    public AltaTenantPropietarioTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<ToastService>();
        Services.AddSingleton<IMediator>(_mediador);
        Services.AddSingleton(SeguridadCuentaPruebas.Enlaces());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void Sin_concesion_global_o_en_impersonacion_no_hay_formulario(bool global, bool impersonacion)
    {
        _mediador.Global = global;
        _mediador.Impersonacion = impersonacion;
        var pagina = Render<AltaTenantPropietario>();
        pagina.FindAll("input").Should().BeEmpty();
        pagina.Find("[role=alert]").TextContent.Should().NotBeNullOrWhiteSpace();
        _mediador.Altas.Should().BeEmpty();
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
            pagina.Find(".alta-confirmacion").TextContent.Should().Contain(confirmacion);
            await pagina.Find("button").ClickAsync(new MouseEventArgs());

            _mediador.Altas.Should().ContainSingle().Which.Should().Be(
                new CrearTenantPropietarioCommand("Frío Sur", "Frío Sur SL", "b-1234567-4", "ana@ejemplo.test", "Ana Ruiz"));
            pagina.Find(".alta-enlace").TextContent.Should().Be(
                $"https://cuentas.example/cuenta/restablecer-contrasena?userId={_mediador.Usuario}&code=activacion-prueba");
            pagina.Find(".alta-datos").TextContent.Should().Contain(pendiente).And.Contain(comprobacion)
                .And.NotMatchRegex(@"(Tenant|Inbound|Outbound|TCE|TEC)");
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
    public async Task El_rechazo_no_expone_la_causa_y_permite_corregir_el_formulario()
    {
        _mediador.Respuesta = Task.FromResult(Result.Fallo<TenantPropietarioCreado>(
            Error.Crear("TenantPropietario.PrimerAdministradorNoCreado", "correo de otra organización")));
        var pagina = await RellenarAsync();
        await pagina.Find("button").ClickAsync(new MouseEventArgs());
        pagina.Find("[role=alert]").TextContent.Should().Contain("No se ha creado nada").And.NotContain("otra organización");
        pagina.Find("button").HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public async Task Bloquea_el_segundo_envio_y_si_se_pierde_la_respuesta_no_afirma_que_haya_revertido()
    {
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
        pagina.FindAll("input, button").Should().BeEmpty();
    }

    private sealed class Mediador : IMediator
    {
        public Guid Usuario { get; } = Guid.NewGuid();
        public bool Global { get; set; } = true;
        public bool Impersonacion { get; set; }
        public List<CrearTenantPropietarioCommand> Altas { get; } = [];
        public Task<Result<TenantPropietarioCreado>>? Respuesta { get; set; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is EsAdministradorPlataformaQuery { LecturaVigente: true })
                return (TResponse)(object)Global;
            if (request is ObtenerIdentidadPlataformaQuery)
                return (TResponse)(object)new IdentidadPlataformaDto(Guid.NewGuid(), Impersonacion ? Guid.NewGuid() : null,
                    Impersonacion ? TipoViaAcceso.SesionPrivilegiada : TipoViaAcceso.Normal, null,
                    Impersonacion ? CapacidadPrivilegio.Impersonacion : null);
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
