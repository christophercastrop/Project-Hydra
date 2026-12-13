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
    private static readonly AvisoInternoAlInicioDto[] Filas =
        [new(EstadoParaAvisoInbound.PendienteDeValidar, "Nave", new DateOnly(2026, 12, 8))];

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

    [Fact]
    public void Solo_se_registra_con_el_interruptor_encendido()
    {
        var apagado = InboundServicios.Registrar(new ServiceCollection());
        apagado.Select(d => d.ImplementationInstance).OfType<ComponenteDeInicio>()
            .Should().NotContain(c => c.Componente == typeof(AvisosInternosAlInicio));

        var configuracion = new ConfigurationManager { ["Inbound:AvisosInternos:Habilitados"] = "true" };
        var encendido = InboundServicios.Registrar(new ServiceCollection(), configuracion);
        encendido.Select(d => d.ImplementationInstance).OfType<ComponenteDeInicio>()
            .Should().ContainSingle(c => c.Componente == typeof(AvisosInternosAlInicio));
    }

    [Fact]
    public void Apagado_ni_siquiera_consulta()
    {
        var mediador = Preparar(_ => Filas, habilitados: false);
        Render<AvisosInternosAlInicio>().Markup.Should().BeNullOrWhiteSpace();
        mediador.Enviadas.Should().BeEmpty();
    }

    [Fact]
    public void Sin_entregas_no_aparece_la_tarjeta()
    {
        Preparar(_ => Array.Empty<AvisoInternoAlInicioDto>());
        Render<AvisosInternosAlInicio>().Markup.Should().BeNullOrWhiteSpace();
        _registro.Entradas.Should().BeEmpty();
    }

    [Fact]
    public void El_error_se_oculta_y_solo_se_registra_el_tipo()
    {
        Preparar(_ => throw new InvalidOperationException("Dato reservado"));
        Render<AvisosInternosAlInicio>().Markup.Should().BeNullOrWhiteSpace();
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

        Render<AvisosInternosAlInicio>().Markup.Should().BeNullOrWhiteSpace();
        _registro.Entradas.Should().BeEmpty();
    }

    [Fact]
    public async Task El_cambio_de_tenant_retira_las_filas_anteriores()
    {
        Preparar(_ => Filas);
        var cut = Render<AvisosInternosAlInicio>();
        cut.Find("li").TextContent.Should().Contain("Nave");
        await cut.InvokeAsync(_seleccion.Cambiar);
        cut.WaitForAssertion(() => cut.FindAll("li").Should().BeEmpty());
    }

    [Theory]
    [InlineData("es-ES", "Avisos internos", "Pendiente de validar", "Ver Centros de Trabajo")]
    [InlineData("ca-ES", "Avisos interns", "Pendent de validar", "Veure els Centres de Treball")]
    public void Muestra_la_situacion_el_centro_y_la_fecha_con_enlace_generico(
        string idioma, string titulo, string situacion, string enlace)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            Preparar(p => p is ObtenerAvisosInternosAlInicioQuery ? Filas : throw new NotSupportedException());
            var cut = Render<AvisosInternosAlInicio>();
            cut.Find("h2").TextContent.Should().Contain(titulo);
            cut.Find("li").TextContent.Should().Contain(situacion).And.Contain("Nave").And.Contain("08/12/2026");
            cut.Find("a[href='/inbound/centros']").TextContent.Should().Be(enlace);
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }
}
