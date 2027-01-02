using Bunit;
using CaeManager.Application.Blindaje42.Commands.RegistrarRespuestaCertificacionTgss;
using CaeManager.Application.Blindaje42.Commands.SolicitarCertificacionTgss;
using CaeManager.Application.Blindaje42.Queries.ObtenerHistorialCertificacionesTgss;
using CaeManager.Domain.Blindaje42;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Blindaje42.Components;
using FluentAssertions;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// El drawer del blindaje 42.1 con operaciones en marcha: el historial es siempre el de la Empresa del título, y la respuesta
/// se guarda con el justificante que se eligió. La respuesta de una solicitud solo se registra una vez.
/// </summary>
public class DrawerBlindaje42CargasYLecturasTests : BunitContext
{
    private readonly Mediador _m = new();

    public DrawerBlindaje42CargasYLecturasTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddScoped<ToastService>();
        Services.AddSingleton(TimeProvider.System);
        Services.AddLocalization();
        Services.AddScoped<IMediator>(_ => _m);
        this.ConRolDeEscritura(Roles.GestorCae);
    }

    private sealed class Mediador : IMediator
    {
        public Dictionary<Guid, TaskCompletionSource<List<SolicitudCertificacionTgssDto>>> Historiales { get; } = [];
        public List<RegistrarRespuestaCertificacionTgssCommand> Respuestas { get; } = [];
        public Exception? FalloDeRegistro { get; set; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            switch (request)
            {
                case ObtenerHistorialCertificacionesTgssQuery q: return (TResponse)(object)await Historiales[q.EmpresaId].Task;
                case SolicitarCertificacionTgssCommand s:
                    new SolicitarCertificacionTgssCommandValidator().ValidateAndThrow(s);
                    return (TResponse)(object)Result.Exito(Guid.NewGuid());
                case RegistrarRespuestaCertificacionTgssCommand c:
                    new RegistrarRespuestaCertificacionTgssCommandValidator().ValidateAndThrow(c);
                    if (FalloDeRegistro is { } fallo) throw fallo;
                    Respuestas.Add(c);
                    return (TResponse)(object)Result.Exito();
                default: throw new NotSupportedException(request.GetType().Name);
            }
        }
        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }

    private sealed class Archivo(string nombre, Task<byte[]> contenido) : IBrowserFile
    {
        public string Name => nombre;
        public DateTimeOffset LastModified => default;
        public long Size => 4;
        public string ContentType => "application/pdf";
        public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default) => new Flujo(contenido);
    }

    private sealed class Flujo(Task<byte[]> contenido) : MemoryStream
    {
        private bool _leido;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_leido) return 0;
            var bytes = await contenido;
            _leido = true;
            bytes.CopyTo(buffer);
            return bytes.Length;
        }
        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
            => await destination.WriteAsync(await contenido, cancellationToken);
    }

    private static SolicitudCertificacionTgssDto Solicitud(Guid id, bool pendiente) => pendiente
        ? new(id, new DateOnly(2026, 9, 1), new DateOnly(2026, 10, 1), null, null, EstadoBlindaje42.PendienteRespuesta, null, false, null)
        : new(id, new DateOnly(2026, 9, 1), new DateOnly(2026, 10, 1), ResultadoCertificacionTgss.SinDescubiertos,
            new DateOnly(2026, 9, 10), EstadoBlindaje42.ExoneradaPorCertificacion, null, true, "evidencia.pdf");

    private IRenderedComponent<DrawerBlindaje42> AbrirAyDespuesB(Guid a, Guid b)
    {
        _m.Historiales[a] = new();
        _m.Historiales[b] = new();
        var cut = Render<DrawerBlindaje42>(p => p.Add(x => x.Visible, true).Add(x => x.ClienteId, Guid.NewGuid())
            .Add(x => x.EmpresaId, a).Add(x => x.EmpresaRazonSocial, "EMPRESA A"));
        cut.Render(p => p.Add(x => x.Visible, false));
        cut.Render(p => p.Add(x => x.Visible, true).Add(x => x.EmpresaId, b).Add(x => x.EmpresaRazonSocial, "EMPRESA B"));
        return cut;
    }

    /// <summary>Con «pendiente», lo que no debe salir es «Registrar respuesta»; sin él, el enlace del justificante.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_historial_de_otra_Empresa_que_termina_tarde_no_se_pinta(bool pendiente)
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), solicitudB = Guid.NewGuid();
        var cut = AbrirAyDespuesB(a, b);

        await cut.InvokeAsync(() => _m.Historiales[a].SetResult([Solicitud(Guid.NewGuid(), pendiente)]));

        cut.Markup.Should().Contain("EMPRESA B").And.NotContain("Solicitada el");
        cut.FindAll("a[href^='/blindaje42/']").Should().BeEmpty();
        cut.FindAll("button").Select(x => x.TextContent.Trim()).Should().NotContain("Registrar respuesta");
        cut.FindComponents<EstadoCargando>().Should().ContainSingle("la carga de B sigue pendiente");

        await cut.InvokeAsync(() => _m.Historiales[b].SetResult([Solicitud(solicitudB, pendiente: false)]));

        cut.WaitForAssertion(() => cut.Find("a[href^='/blindaje42/']").GetAttribute("href").Should().Contain(solicitudB.ToString()));
    }

    [Fact]
    public async Task El_fallo_tardio_de_otra_Empresa_no_se_ensena_como_propio()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var cut = AbrirAyDespuesB(a, b);
        await cut.InvokeAsync(() => _m.Historiales[b].SetResult([Solicitud(Guid.NewGuid(), pendiente: false)]));

        await cut.InvokeAsync(() => _m.Historiales[a].SetException(new InvalidOperationException()));

        cut.WaitForAssertion(() => cut.FindAll("a[href^='/blindaje42/']").Should().ContainSingle());
        cut.Markup.Should().NotContain("No pudimos cargar el historial");
    }

    private async Task<IRenderedComponent<DrawerBlindaje42>> AbrirRespuestaAsync()
    {
        var a = Guid.NewGuid();
        _m.Historiales[a] = new();
        _m.Historiales[a].SetResult([Solicitud(Guid.NewGuid(), true)]);
        var cut = Render<DrawerBlindaje42>(p => p.Add(x => x.Visible, true).Add(x => x.ClienteId, Guid.NewGuid()).Add(x => x.EmpresaId, a));
        await RellenarRespuestaAsync(cut);
        return cut;
    }

    private static async Task RellenarRespuestaAsync(IRenderedComponent<DrawerBlindaje42> cut)
    {
        await cut.FindAll("button").Single(x => x.TextContent.Trim() == "Registrar respuesta").ClickAsync(new MouseEventArgs());
        var sel = cut.FindComponents<CampoSelect>().Single(c => c.Instance.Etiqueta == "Resultado");
        await cut.InvokeAsync(() => sel.Instance.ValorChanged.InvokeAsync(nameof(ResultadoCertificacionTgss.SinDescubiertos)));
    }

    private static Task Soltar(IRenderedComponent<DrawerBlindaje42> cut, IBrowserFile f)
    {
        var zona = cut.FindComponent<ZonaSoltarArchivo>();
        return cut.InvokeAsync(() => zona.Instance.OnChange.InvokeAsync(new InputFileChangeEventArgs([f])));
    }

    private static Task Guardar(IRenderedComponent<DrawerBlindaje42> cut) =>
        cut.FindAll("button").Single(x => x.TextContent.Trim() == "Guardar respuesta").ClickAsync(new MouseEventArgs());

    [Fact]
    public async Task Solicitud_futura_muestra_el_motivo_y_conserva_las_observaciones()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var empresa = Guid.NewGuid();
        _m.Historiales[empresa] = new();
        _m.Historiales[empresa].SetResult([]);
        var cut = Render<DrawerBlindaje42>(p => p.Add(x => x.Visible, true).Add(x => x.ClienteId, Guid.NewGuid()).Add(x => x.EmpresaId, empresa));
        var fecha = cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Fecha de la nueva solicitud");
        await cut.InvokeAsync(() => fecha.Instance.ValorChanged.InvokeAsync("2099-01-01"));
        await cut.InvokeAsync(() => cut.FindComponent<CampoTextarea>().Instance.ValorChanged.InvokeAsync("Revisar el lunes"));

        await cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Registrar solicitud").ClickAsync(new MouseEventArgs());

        cut.Find("[role=alert]").TextContent.Should().Contain("La fecha de solicitud no puede ser futura.");
        cut.FindComponent<CampoTextarea>().Instance.Valor.Should().Be("Revisar el lunes");
    }

    [Fact]
    public async Task Respuesta_futura_conserva_el_resultado_y_el_justificante_para_corregir_solo_la_fecha()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var cut = await AbrirRespuestaAsync();
        await Soltar(cut, new Archivo("a.pdf", Task.FromResult("%PDF-"u8.ToArray())));
        var fecha = cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Fecha de respuesta");
        await cut.InvokeAsync(() => fecha.Instance.ValorChanged.InvokeAsync("2099-01-01"));
        await Guardar(cut);

        cut.Find("[role=alert]").TextContent.Should().Contain("La fecha de respuesta no puede ser futura.");
        _m.Respuestas.Should().BeEmpty();
        await cut.InvokeAsync(() => fecha.Instance.ValorChanged.InvokeAsync("2026-09-10"));
        await Guardar(cut);
        var registrada = _m.Respuestas.Should().ContainSingle().Which;
        registrada.Resultado.Should().Be(ResultadoCertificacionTgss.SinDescubiertos);
        registrada.EvidenciaContenido.Should().Equal("%PDF-"u8.ToArray());
    }

    [Fact]
    public async Task Un_fallo_inesperado_no_expone_la_excepcion_ni_borra_la_respuesta()
    {
        var cut = await AbrirRespuestaAsync();
        _m.FalloDeRegistro = new IOException("detalle interno");
        await Guardar(cut);
        cut.Find("[role=alert]").TextContent.Should().Contain("Revisa el historial").And.NotContain("detalle interno");
        _m.FalloDeRegistro = null;
        await Guardar(cut);
        _m.Respuestas.Should().ContainSingle();
    }

    [Fact]
    public async Task No_se_guarda_mientras_se_lee_el_justificante_y_despues_va_con_el()
    {
        var cut = await AbrirRespuestaAsync();
        var lectura = new TaskCompletionSource<byte[]>();
        var soltar = Soltar(cut, new Archivo("a.pdf", lectura.Task));

        cut.FindAll("button").Single(x => x.TextContent.Trim() == "Guardar respuesta").HasAttribute("disabled").Should().BeTrue();
        await Guardar(cut);
        _m.Respuestas.Should().BeEmpty();

        await cut.InvokeAsync(() => lectura.SetResult([1]));
        await soltar;
        await Guardar(cut);
        _m.Respuestas.Should().ContainSingle().Which.EvidenciaContenido.Should().Equal(1);
    }

    [Fact]
    public async Task Si_falla_la_sustitucion_no_se_guarda_el_anterior_ni_sin_justificante_hasta_cancelar()
    {
        var cut = await AbrirRespuestaAsync();
        await Soltar(cut, new Archivo("a.pdf", Task.FromResult(new byte[] { 1 })));
        await Soltar(cut, new Archivo("b.pdf", Task.FromException<byte[]>(new IOException())));

        cut.Markup.Should().Contain("No se pudo leer el archivo").And.NotContain("a.pdf");
        await Guardar(cut);
        _m.Respuestas.Should().BeEmpty();
        cut.Markup.Should().Contain("No se pudo leer el archivo", "el motivo sigue a la vista");

        await cut.FindAll(".workspace-tarjeta-requisito-acciones button").Single(x => x.TextContent.Trim() == "Cancelar").ClickAsync(new MouseEventArgs());
        cut.Markup.Should().NotContain("No se pudo leer el archivo");
        await RellenarRespuestaAsync(cut);
        await Guardar(cut);
        _m.Respuestas.Should().ContainSingle().Which.EvidenciaContenido.Should().BeNull("se registró sin justificante a propósito");
    }

    [Fact]
    public async Task La_lectura_de_una_respuesta_cancelada_no_llega_a_la_siguiente()
    {
        var cut = await AbrirRespuestaAsync();
        var lectura = new TaskCompletionSource<byte[]>();
        var soltar = Soltar(cut, new Archivo("a.pdf", lectura.Task));
        await cut.FindAll(".workspace-tarjeta-requisito-acciones button").Single(x => x.TextContent.Trim() == "Cancelar").ClickAsync(new MouseEventArgs());
        await RellenarRespuestaAsync(cut);

        await cut.InvokeAsync(() => lectura.SetResult([1]));
        await soltar;

        await Guardar(cut);
        _m.Respuestas.Should().ContainSingle().Which.EvidenciaContenido.Should().BeNull();
    }
}
