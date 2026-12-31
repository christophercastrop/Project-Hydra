using Bunit;
using CaeManager.Application.Exportacion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Exportacion;
using CaeManager.Web.Features.Cumplimiento;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace CaeManager.Web.Tests;

internal sealed class ConsultaExportacionesDePrueba : IConsultaExportacionesCompletas
{
    public Result<IReadOnlyList<EstadoExportacionCompletaDto>> Respuesta { get; set; } =
        Result.Exito<IReadOnlyList<EstadoExportacionCompletaDto>>([]);
    public int Consultas { get; private set; }

    public Task<Result<IReadOnlyList<EstadoExportacionCompletaDto>>> ConsultarAsync(CancellationToken cancellationToken)
    {
        Consultas++;
        return Task.FromResult(Respuesta);
    }
}

public class ExportacionOrganizacionTests : BunitContext
{
    private static readonly DateTime Ahora = new(2026, 12, 27, 10, 0, 0, DateTimeKind.Utc);
    private readonly ConsultaExportacionesDePrueba _consulta = new();
    private readonly DescargaJs _js = new();

    private IRenderedComponent<ExportacionOrganizacion> Mostrar(MediadorPorFuncion mediador)
    {
        Services.AddLocalization();
        Services.AddSingleton<IMediator>(mediador);
        Services.AddSingleton<IConsultaExportacionesCompletas>(_consulta);
        Services.AddSingleton<IJSRuntime>(_js);
        return Render<ExportacionOrganizacion>();
    }

    private static Task Pulsar(IRenderedComponent<ExportacionOrganizacion> cut, string texto) =>
        cut.FindAll("button").Single(b => b.TextContent.Contains(texto)).ClickAsync(new MouseEventArgs());

    [Fact]
    public async Task La_solicitud_exige_confirmar_y_solo_se_muestra_la_contrasena_una_vez()
    {
        var mediador = new MediadorPorFuncion(p => p is SolicitarExportacionCompletaCommand
            ? Result.Exito(new SolicitudExportacionCompletaRegistrada(Guid.NewGuid(), "prueba-local", Ahora))
            : throw new InvalidOperationException());
        var cut = Mostrar(mediador);
        _consulta.Consultas.Should().Be(0);
        await Pulsar(cut, "Consultar");
        await Pulsar(cut, "Solicitar");
        await Pulsar(cut, "Cancelar");
        mediador.Enviadas.Should().BeEmpty();
        await Pulsar(cut, "Solicitar");
        await Pulsar(cut, "Confirmar");
        cut.Find("code").TextContent.Should().Be("prueba-local");
        cut.FindAll("input, form").Should().BeEmpty();
        await Pulsar(cut, "Ocultar");
        await Pulsar(cut, "Consultar");
        cut.Markup.Should().NotContain("prueba-local");
        mediador.Enviadas.Should().ContainSingle().Which.Should().BeOfType<SolicitarExportacionCompletaCommand>();
    }

    [Fact]
    public async Task El_rechazo_al_actualizar_retira_la_descarga_y_la_solicitud()
    {
        OfrecerZip();
        var cut = Mostrar(new MediadorPorFuncion(_ => throw new InvalidOperationException()));
        await Pulsar(cut, "Consultar");
        cut.Markup.Should().Contain("Descargar ZIP");
        _consulta.Respuesta = Result.Fallo<IReadOnlyList<EstadoExportacionCompletaDto>>(AutoridadExportacionCompleta.TotpReciente);
        await Pulsar(cut, "Consultar");
        cut.Find("[role=alert]").TextContent.Should().Contain("verificación");
        cut.FindAll("button").Should().ContainSingle().Which.TextContent.Should().Contain("Consultar");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_comando_revalida_el_id_antes_de_entregar_el_flujo(bool autorizada)
    {
        var id = OfrecerZip();
        using var flujo = new MemoryStream([1, 2, 3]);
        var mediador = new MediadorPorFuncion(_ => autorizada
            ? Result.Exito(new ExportacionCompletaDescargable(flujo, "prueba.zip", 3, resultado => Task.CompletedTask))
            : Result.Fallo<ExportacionCompletaDescargable>(ErroresDescargaExportacionCompleta.NoDisponible));
        var cut = Mostrar(mediador);
        await Pulsar(cut, "Consultar");
        mediador.Enviadas.Should().BeEmpty();
        await Pulsar(cut, "Descargar");
        mediador.Enviadas.Should().ContainSingle().Which.Should().Be(new DescargarExportacionCompletaCommand(id));
        if (autorizada)
        {
            _js.Argumentos.Should().NotBeNull();
            _js.Argumentos![0].Should().BeOfType<DotNetStreamReference>().Which.Stream.Should().BeSameAs(flujo);
            _js.Argumentos![1].Should().Be("prueba.zip");
            _js.Argumentos![2].Should().Be(3L);
            flujo.CanRead.Should().BeFalse();
        }
        else
        {
            _js.Argumentos.Should().BeNull();
            cut.Find("[role=alert]").TextContent.Should().Contain("No se puede descargar");
            cut.FindAll("button").Should().ContainSingle().Which.TextContent.Should().Contain("Consultar");
        }
    }

    [Theory]
    [InlineData(true, ResultadoTransferenciaZip.EnlaceOfrecido)]
    [InlineData(false, ResultadoTransferenciaZip.VistaRetirada)]
    [InlineData(null, null)]
    public async Task Solo_se_confirma_el_enlace_si_responde_el_navegador(bool? ofrecido, ResultadoTransferenciaZip? esperado)
    {
        OfrecerZip();
        _js.Ofrecido = ofrecido;
        var resultados = new List<ResultadoTransferenciaZip>();
        using var flujo = new MemoryStream([1, 2, 3]);
        var archivo = new ExportacionCompletaDescargable(flujo, "prueba.zip", 3, resultado =>
        {
            resultados.Add(resultado);
            return Task.CompletedTask;
        });
        var cut = Mostrar(new MediadorPorFuncion(_ => Result.Exito(archivo)));
        await Pulsar(cut, "Consultar");
        await Pulsar(cut, "Descargar");

        if (esperado.HasValue)
            resultados.Should().Equal(esperado.Value);
        else
            resultados.Should().BeEmpty();
        flujo.CanRead.Should().BeFalse();
    }

    private Guid OfrecerZip()
    {
        var fila = new EstadoExportacionCompletaDto(Guid.NewGuid(), Ahora, EstadoSolicitudExportacionCompleta.Lista, Ahora.AddDays(7));
        _consulta.Respuesta = Result.Exito<IReadOnlyList<EstadoExportacionCompletaDto>>([fila]);
        return fila.Id;
    }

    private sealed class DescargaJs : IJSRuntime, IJSObjectReference
    {
        public bool? Ofrecido { get; set; } = true;
        public object?[]? Argumentos { get; private set; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, default, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier == "import" && args?[0] is "./js/exportacion-completa.js")
                return ValueTask.FromResult((TValue)(object)this);
            if (identifier == "descargar")
            {
                Argumentos = args;
                if (Ofrecido is null)
                    throw new JSDisconnectedException("Sin respuesta");
                return ValueTask.FromResult((TValue)(object)Ofrecido.Value);
            }
            return ValueTask.FromResult(default(TValue)!);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
