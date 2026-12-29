using Bunit;
using CaeManager.Application.Configuracion.Commands.ActualizarSeguridadAcceso;
using CaeManager.Application.Configuracion.Queries;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Configuracion.Components;
using FluentAssertions;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>Tarjeta «Seguridad de acceso» de <c>/configuracion</c>: la pantalla no autoriza, solo ofrece.</summary>
public class SeguridadAccesoTarjetaTests : BunitContext
{
    public SeguridadAccesoTarjetaTests() => Services.AddLocalization();

    private MediatorFalso Montar(SeguridadAccesoDto? ajuste, Exception? alLeer = null)
    {
        var mediator = new MediatorFalso { Ajuste = ajuste, AlLeer = alLeer };
        Services.AddScoped<IMediator>(_ => mediator);
        Services.AddScoped<ToastService>();
        return mediator;
    }

    [Fact]
    public void Quien_no_puede_editar_no_ve_la_tarjeta()
    {
        Montar(new SeguridadAccesoDto(30, false, PuedeEditar: false));

        Render<SeguridadAccesoTarjeta>().FindAll("[data-testid=seguridad-acceso]").Should().BeEmpty();
    }

    [Fact]
    public void Si_la_lectura_falla_la_tarjeta_no_se_pinta_ni_rompe_la_pantalla()
    {
        Montar(null, new InvalidOperationException());

        Render<SeguridadAccesoTarjeta>().FindAll("[data-testid=seguridad-acceso]").Should().BeEmpty();
    }

    /// <summary>
    /// M-06: sin aviso, la tarjeta ausente por un fallo de lectura era indistinguible de «no tienes
    /// permiso». El usuario debe enterarse de que no se pudo cargar.
    /// </summary>
    [Fact]
    public void Si_la_lectura_falla_avisa_al_usuario_de_que_no_se_pudo_cargar()
    {
        Montar(null, new InvalidOperationException());

        Render<SeguridadAccesoTarjeta>();

        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle()
            .Which.Tono.Should().Be(TonoToast.Error);
    }

    [Fact]
    public void Quien_no_puede_editar_no_recibe_ningun_aviso()
    {
        Montar(new SeguridadAccesoDto(30, false, PuedeEditar: false));

        Render<SeguridadAccesoTarjeta>();

        Services.GetRequiredService<ToastService>().Mensajes.Should().BeEmpty();
    }

    [Fact]
    public void Muestra_el_plazo_y_el_interruptor_con_sus_atributos_de_accesibilidad()
    {
        Montar(new SeguridadAccesoDto(20, false, PuedeEditar: true));

        var tarjeta = Render<SeguridadAccesoTarjeta>();

        tarjeta.Find("#seg-minutos").GetAttribute("value").Should().Be("20");
        var interruptor = tarjeta.Find("[role=switch]");
        interruptor.GetAttribute("aria-checked").Should().Be("false");
        interruptor.GetAttribute("aria-labelledby").Should().Be("seg-dos-pasos");
        tarjeta.FindAll("#seg-dos-pasos-aviso").Should().BeEmpty();
    }

    [Fact]
    public void Al_activar_la_exigencia_avisa_de_las_cuentas_sin_verificacion()
    {
        Montar(new SeguridadAccesoDto(30, false, PuedeEditar: true));
        var tarjeta = Render<SeguridadAccesoTarjeta>();

        tarjeta.Find("[role=switch]").Click();

        tarjeta.Find("[role=switch]").GetAttribute("aria-checked").Should().Be("true");
        tarjeta.Find("#seg-dos-pasos-aviso").GetAttribute("role").Should().Be("status");
    }

    [Fact]
    public void El_mismo_cambio_de_plazo_envia_el_mismo_comando_con_cualquier_segundo_factor()
    {
        var mediator = Montar(new SeguridadAccesoDto(30, false, PuedeEditar: true));
        foreach (var exige in new[] { false, true })
        {
            mediator.Ajuste = new SeguridadAccesoDto(30, exige, PuedeEditar: true);
            var tarjeta = Render<SeguridadAccesoTarjeta>();
            tarjeta.Find("#seg-minutos").Change("20");
            tarjeta.Find(".seguridad-acciones button").Click();
        }

        mediator.Comandos.Should().HaveCount(2);
        mediator.Comandos[0].Should().Be(mediator.Comandos[1], "el segundo factor no forma parte del cambio");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void El_mismo_cambio_de_segundo_factor_envia_el_mismo_comando_con_cualquier_plazo(bool exige)
    {
        var mediator = Montar(new SeguridadAccesoDto(30, exige, PuedeEditar: true));
        foreach (var minutos in new[] { 30, 10 })
        {
            mediator.Ajuste = new SeguridadAccesoDto(minutos, exige, PuedeEditar: true);
            var tarjeta = Render<SeguridadAccesoTarjeta>();
            tarjeta.Find("[role=switch]").Click();
            tarjeta.Find(".seguridad-acciones button").Click();
        }

        mediator.Comandos.Should().HaveCount(2);
        mediator.Comandos[0].Should().Be(mediator.Comandos[1], "el plazo no forma parte del cambio");
    }

    [Fact]
    public void Guardar_envia_el_plazo_y_la_exigencia_escritos()
    {
        var mediator = Montar(new SeguridadAccesoDto(30, false, PuedeEditar: true));
        var tarjeta = Render<SeguridadAccesoTarjeta>();

        tarjeta.Find("#seg-minutos").Change("20");
        tarjeta.Find("[role=switch]").Click();
        tarjeta.Find(".seguridad-acciones button").Click();

        mediator.Comandos.Should().ContainSingle().Which.Should().Be(
            new ActualizarSeguridadAccesoCommand(new(30, 20), new(false, true)));
    }

    [Fact]
    public void Cada_guardado_parte_de_lo_confirmado_y_omite_lo_que_no_se_edito()
    {
        var mediator = Montar(new SeguridadAccesoDto(30, true, PuedeEditar: true));
        var tarjeta = Render<SeguridadAccesoTarjeta>();
        tarjeta.Find("#seg-minutos").Change("10");
        tarjeta.Find(".seguridad-acciones button").Click();
        tarjeta.Find(".seguridad-acciones button").HasAttribute("disabled").Should().BeTrue();
        tarjeta.Find("[role=switch]").Click();
        tarjeta.Find(".seguridad-acciones button").Click();
        tarjeta.Find("#seg-minutos").Change("30");
        tarjeta.Find(".seguridad-acciones button").Click();

        mediator.Comandos.Should().Equal(
            new ActualizarSeguridadAccesoCommand(new(30, 10), null),
            new ActualizarSeguridadAccesoCommand(null, new(true, false)),
            new ActualizarSeguridadAccesoCommand(new(10, 30), null));
    }

    [Fact]
    public void Un_conflicto_conserva_lo_escrito_y_la_lectura_original()
    {
        var mediator = Montar(new SeguridadAccesoDto(30, false, PuedeEditar: true));
        mediator.AlGuardar = _ => Result.Fallo(ActualizarSeguridadAccesoCommandHandler.Conflicto);
        var tarjeta = Render<SeguridadAccesoTarjeta>();
        tarjeta.Find("#seg-minutos").Change("12");
        tarjeta.Find("[role=switch]").Click();
        tarjeta.Find(".seguridad-acciones button").Click();

        tarjeta.Find("[role=alert]").TextContent.Should().Contain(ActualizarSeguridadAccesoCommandHandler.Conflicto.Mensaje);
        tarjeta.Find("#seg-minutos").GetAttribute("value").Should().Be("12");
        tarjeta.Find("[role=switch]").GetAttribute("aria-checked").Should().Be("true");
        tarjeta.Find("#seg-minutos").Change("15");
        tarjeta.Find(".seguridad-acciones button").Click();
        mediator.Comandos.Should().Equal(
            new ActualizarSeguridadAccesoCommand(new(30, 12), new(false, true)),
            new ActualizarSeguridadAccesoCommand(new(30, 15), new(false, true)));
    }

    [Fact]
    public void Un_valor_vacio_no_se_toma_por_el_anterior()
    {
        var mediator = Montar(new SeguridadAccesoDto(30, false, PuedeEditar: true));
        var tarjeta = Render<SeguridadAccesoTarjeta>();

        tarjeta.Find("#seg-minutos").Change("");
        tarjeta.Find(".seguridad-acciones button").Click();

        mediator.Comandos.Should().ContainSingle().Which.Should().Be(new ActualizarSeguridadAccesoCommand(new(30, 0), null));
    }

    [Fact]
    public void Un_error_de_validacion_marca_el_campo()
    {
        var mediator = Montar(new SeguridadAccesoDto(30, false, PuedeEditar: true));
        mediator.AlGuardar = _ => throw new ValidationException(
            [new ValidationFailure("MinutosInactividadSesion", "Introduce un valor entre 5 y 30 minutos.")]);
        var tarjeta = Render<SeguridadAccesoTarjeta>();

        tarjeta.Find("#seg-minutos").Change("4");
        tarjeta.Find(".seguridad-acciones button").Click();

        tarjeta.Find("#seg-minutos").GetAttribute("aria-invalid").Should().Be("true");
        tarjeta.Find("#seg-minutos").GetAttribute("aria-describedby").Should().Be("seg-minutos-error seg-minutos-ayuda");
        tarjeta.Find("#seg-minutos-error").TextContent.Should().Contain("Introduce un valor entre 5 y 30 minutos.");
    }

    [Fact]
    public void Un_rechazo_del_comando_se_muestra_como_aviso()
    {
        var mediator = Montar(new SeguridadAccesoDto(30, false, PuedeEditar: true));
        mediator.AlGuardar = _ => Result.Fallo(Error.Crear("X", "Solo el Administrador."));
        var tarjeta = Render<SeguridadAccesoTarjeta>();

        tarjeta.Find("[role=switch]").Click();
        tarjeta.Find(".seguridad-acciones button").Click();

        tarjeta.Find("[role=alert]").TextContent.Should().Contain("Solo el Administrador.");
    }

    private sealed class MediatorFalso : IMediator
    {
        public SeguridadAccesoDto? Ajuste { get; set; }
        public Exception? AlLeer { get; init; }
        public Func<ActualizarSeguridadAccesoCommand, Result> AlGuardar { get; set; } = _ => Result.Exito();
        public List<ActualizarSeguridadAccesoCommand> Comandos { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            switch (request)
            {
                case ObtenerSeguridadAccesoQuery:
                    if (AlLeer is not null) throw AlLeer;
                    return Task.FromResult((TResponse)(object)Ajuste!);
                case ActualizarSeguridadAccesoCommand comando:
                    Comandos.Add(comando);
                    return Task.FromResult((TResponse)(object)AlGuardar(comando));
                default:
                    throw new NotSupportedException(request.GetType().Name);
            }
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
}
