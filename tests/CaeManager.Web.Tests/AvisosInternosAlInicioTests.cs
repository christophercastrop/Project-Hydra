using System.Globalization;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ReglasAviso;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Web.Components.Inicio;
using CaeManager.Web.Features.Inbound;
using CaeManager.Web.Features.Inbound.Configuracion.ReglasAviso;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CaeManager.Web.Tests;

public sealed class AvisosInternosAlInicioTests : BunitContext
{
    private sealed class Seleccion : ITenantActual, IAvisoSeleccionRetirada
    {
        public Guid? TenantId { get; private set; } = Guid.NewGuid();
        public event Action<Guid>? TenantSeleccionadoRetirado;

        public void Cambiar()
        {
            var anterior = TenantId!.Value;
            TenantId = Guid.NewGuid();
            TenantSeleccionadoRetirado?.Invoke(anterior);
        }
    }

    private readonly Seleccion _seleccion = new();
    private readonly RegistroQueCapturaTodo<AvisosInternosAlInicio> _registro = new();
    private static readonly AvisosAlInicioDto Filas = new(
        [new(EstadoParaAvisoInbound.Vigente, "Nave", new DateOnly(2026, 12, 8), new DateOnly(2026, 12, 15))], 1);

    private MediadorPorFuncion Preparar(Func<object, object?> leer, bool habilitados = true)
    {
        var mediador = new MediadorPorFuncion(leer);
        Services.AddLocalization();
        Services.AddSingleton<ISender>(mediador);
        Services.AddSingleton<ITenantActual>(_seleccion);
        Services.AddSingleton<ILogger<AvisosInternosAlInicio>>(_registro);
        Services.AddSingleton(new OpcionesAvisosInternosInbound(habilitados));
        return mediador;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("invalido")]
    [InlineData("false")]
    public void La_disponibilidad_se_lee_de_la_configuracion_actual(string? inicial)
    {
        var configuracion = new ConfigurationManager { [OpcionesAvisosInternosInbound.Clave] = inicial };
        var servicios = InboundServicios.Registrar(new ServiceCollection(), configuracion);
        servicios.Select(d => d.ImplementationInstance).OfType<ComponenteDeInicio>()
            .Should().ContainSingle(c => c.Componente == typeof(AvisosInternosAlInicio));
        var opciones = servicios.Select(d => d.ImplementationInstance).OfType<OpcionesAvisosInternosInbound>().Single();
        opciones.Habilitados.Should().BeFalse();
        configuracion[OpcionesAvisosInternosInbound.Clave] = " TRUE ";
        opciones.Habilitados.Should().BeTrue();
        configuracion[OpcionesAvisosInternosInbound.Clave] = "";
        opciones.Habilitados.Should().BeFalse();
    }

    [Fact]
    public async Task Al_desmontar_cancela_la_lectura_sin_registrar_un_error()
    {
        Preparar(_ => throw new InvalidOperationException());
        var lectura = new LecturaPendiente();
        Services.AddSingleton<ISender>(lectura);
        var cut = Render<AvisosInternosAlInicio>();
        cut.WaitForAssertion(() => lectura.Token.CanBeCanceled.Should().BeTrue());
        await DisposeComponentsAsync();
        lectura.Token.IsCancellationRequested.Should().BeTrue();
        _registro.Entradas.Should().BeEmpty();
    }

    private sealed class LecturaPendiente : ISender
    {
        public CancellationToken Token { get; private set; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Token = cancellationToken;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException();
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [Fact]
    public void Avisa_de_la_lectura_parcial_y_de_las_filas_que_no_caben()
    {
        Preparar(_ => new AvisosAlInicioDto(Enumerable.Repeat(Filas.Elementos.Single(), 10).ToArray(), 12, true));
        var cut = Render<AvisosInternosAlInicio>();
        cut.WaitForAssertion(() =>
        {
            cut.Find("[role=status]").TextContent.Should().Contain("Faltan avisos");
            cut.FindAll("li").Should().HaveCount(10);
            cut.Markup.Should().Contain("10 de 12");
        });
    }

    [Fact]
    public void Apagado_ni_siquiera_consulta()
    {
        var mediador = Preparar(_ => Filas, habilitados: false);
        var cut = Render<AvisosInternosAlInicio>();
        cut.WaitForAssertion(() => cut.Markup.Should().BeNullOrWhiteSpace());
        mediador.Enviadas.Should().BeEmpty();
    }

    [Fact]
    public void Sin_entregas_no_aparece_la_tarjeta()
    {
        Preparar(_ => AvisosAlInicioDto.Vacio);
        var cut = Render<AvisosInternosAlInicio>();
        cut.WaitForAssertion(() => cut.Markup.Should().BeNullOrWhiteSpace());
        _registro.Entradas.Should().BeEmpty();
    }

    [Fact]
    public void El_error_se_distingue_del_vacio_y_solo_se_registra_el_tipo()
    {
        Preparar(_ => throw new InvalidOperationException("Dato reservado"));
        var cut = Render<AvisosInternosAlInicio>();
        cut.WaitForAssertion(() => cut.Find("[role=status]").TextContent.Should().Contain("No se han podido consultar"));
        cut.Markup.Should().NotContain("Dato reservado");
        var entrada = _registro.Entradas.Should().ContainSingle().Which;
        entrada.Excepcion.Should().BeNull();
        entrada.Contenido.Should().Contain(nameof(InvalidOperationException)).And.NotContain("Dato reservado");
    }

    [Fact]
    public void Si_cambia_el_tenant_durante_la_lectura_descarta_la_respuesta()
    {
        Preparar(_ =>
        {
            _seleccion.Cambiar();
            return Filas;
        });

        var cut = Render<AvisosInternosAlInicio>();
        cut.WaitForAssertion(() => cut.Markup.Should().BeNullOrWhiteSpace());
        _registro.Entradas.Should().BeEmpty();
    }

    [Fact]
    public async Task El_cambio_de_tenant_retira_las_filas_anteriores()
    {
        Preparar(_ => Filas);
        var cut = Render<AvisosInternosAlInicio>();
        cut.WaitForAssertion(() => cut.Find("li").TextContent.Should().Contain("Nave"));
        await cut.InvokeAsync(_seleccion.Cambiar);
        cut.WaitForAssertion(() => cut.FindAll("li").Should().BeEmpty());
    }

    [Theory]
    [InlineData("es-ES", "y 2 más")]
    [InlineData("ca-ES", "i 2 més")]
    public void El_resumen_localiza_el_numero_de_Centros_adicionales(string idioma, string sufijo)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            Preparar(_ => new AvisosAlInicioDto(
                [new(null, "A, B, C", new DateOnly(2026, 12, 8)) { CentrosAdicionales = 2 }], 1));
            var cut = Render<AvisosInternosAlInicio>();
            cut.WaitForAssertion(() => cut.Find("li").TextContent.Should().Contain($"A, B, C {sufijo}"));
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Theory]
    [InlineData("es-ES", "Avisos internos", "Próximo vencimiento", "Ver Centros de Trabajo")]
    [InlineData("ca-ES", "Avisos interns", "Venciment proper", "Veure els Centres de Treball")]
    public void Muestra_el_vencimiento_real_y_no_el_dia_del_aviso_con_enlace_generico(
        string idioma, string titulo, string situacion, string enlace)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            Preparar(p => p is ObtenerAvisosInternosAlInicioQuery ? Filas : throw new NotSupportedException());
            var cut = Render<AvisosInternosAlInicio>();
            cut.WaitForAssertion(() =>
            {
                cut.Find("h2").TextContent.Should().Contain(titulo);
                cut.Find("li").TextContent.Should().Contain(situacion).And.Contain("Nave").And.Contain("15/12/2026")
                    .And.NotContain("08/12/2026");
                cut.Find("a[href='/inbound/centros']").TextContent.Should().Be(enlace);
            });
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }
}
