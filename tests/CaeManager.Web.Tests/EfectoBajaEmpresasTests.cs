using Bunit;
using CaeManager.Application.Empresas.Queries.ObtenerEfectoBajaEmpresas;
using CaeManager.Web.Features.Empresas.Components;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public class EfectoBajaEmpresasTests : BunitContext
{
    private readonly Mediador _mediador = new();

    public EfectoBajaEmpresasTests()
    {
        Services.AddLocalization();
        Services.AddSingleton<IMediator>(_mediador);
    }

    [Fact]
    public void Dice_a_que_contratos_corta_el_acceso_y_en_que_Centros_figura()
    {
        _mediador.Respuesta = _ => Task.FromResult(new EfectoBajaEmpresasDto(
            [new("Nave norte", "Mantenimiento", new(2026, 11, 2)), new("Nave sur", null, new(2026, 11, 3)),
             new("Muelle", "Limpieza", new(2026, 11, 4), SoloComoSubcontratada: true)],
            ["Oficina"], true, true));

        var cut = Render<EfectoBajaEmpresas>(p => p.Add(c => c.EmpresaIds, [Guid.NewGuid()]));

        cut.FindAll("li").Select(l => l.TextContent).Should().Equal(
            "Nave norte · Mantenimiento", "Nave sur · contrato desde el 03/11/2026", "Muelle · Limpieza", "Oficina");
        cut.FindAll("p").Select(p => p.TextContent).Should().HaveCount(5)
            .And.Contain(t => t.StartsWith("Desde mañana,")).And.Contain("Hay más Centros afectados que tú no ves.")
            .And.Contain(t => t.StartsWith("Hay contratos de acceso que tú no ves."));
    }

    [Fact]
    public void Resume_una_lista_larga()
    {
        _mediador.Respuesta = _ => Task.FromResult(new EfectoBajaEmpresasDto(
            [], Enumerable.Range(1, 11).Select(n => $"Centro {n}").ToList(), false, false));

        var cut = Render<EfectoBajaEmpresas>(p => p.Add(c => c.EmpresaIds, [Guid.NewGuid()]));

        cut.FindAll("li").Should().HaveCount(9);
        cut.FindAll("li")[^1].TextContent.Should().Be("y 3 más");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Avisa_mientras_lee_para_que_no_se_confirme_y_deja_seguir_al_terminar(bool falla)
    {
        var lectura = new TaskCompletionSource<EfectoBajaEmpresasDto>();
        _mediador.Respuesta = _ => lectura.Task;
        var avisos = new List<bool>();

        var cut = Render<EfectoBajaEmpresas>(p => p.Add(c => c.EmpresaIds, [Guid.NewGuid()]).Add(c => c.CargandoChanged, avisos.Add));
        avisos.Should().Equal(true);

        if (falla)
            lectura.SetException(new InvalidOperationException());
        else
            lectura.SetResult(new EfectoBajaEmpresasDto([], [], false, false));
        cut.WaitForAssertion(() => avisos.Should().Equal(true, false));
    }

    [Fact]
    public async Task Una_lectura_que_termina_con_el_dialogo_cerrado_no_avisa()
    {
        var lectura = new TaskCompletionSource<EfectoBajaEmpresasDto>();
        _mediador.Respuesta = _ => lectura.Task;
        var avisos = new List<bool>();
        var cut = Render<EfectoBajaEmpresas>(p => p.Add(c => c.EmpresaIds, [Guid.NewGuid()]).Add(c => c.CargandoChanged, avisos.Add));

        await cut.InvokeAsync(cut.Instance.Dispose);
        await cut.InvokeAsync(() => lectura.SetResult(new EfectoBajaEmpresasDto([], [], false, false)));

        avisos.Should().Equal(true);
    }

    [Theory]
    [InlineData("Empresas/Pages/Empresas")]
    [InlineData("Clientes/Pages/Clientes")]
    [InlineData("Clientes/Pages/ClienteDetalle")]
    [InlineData("Subcontratas/Pages/Subcontratas")]
    [InlineData("Subcontratas/Pages/SubcontrataDetalle")]
    public void El_dialogo_de_cada_pagina_espera_a_que_se_lea_el_efecto(string pagina)
    {
        var raiz = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(raiz.FullName, "CaeManager.slnx")))
            raiz = raiz.Parent!;
        var texto = File.ReadAllText(Path.Combine(raiz.FullName, "src", "CaeManager.Web", "Features", pagina + ".razor"));

        var fin = texto.IndexOf("EfectoBajaEmpresas EmpresaIds=", StringComparison.Ordinal);
        var dialogo = texto[texto.LastIndexOf("<DialogoConfirmacion", fin, StringComparison.Ordinal)..texto.IndexOf("/>", fin, StringComparison.Ordinal)];
        dialogo.Should().Contain("ConfirmarDeshabilitado=\"_leyendoEfectoBaja\"").And.Contain("CargandoChanged=\"v => _leyendoEfectoBaja = v\"");
    }

    [Fact]
    public void Si_no_se_puede_leer_avisa_igual_de_que_se_corta_el_acceso()
    {
        _mediador.Respuesta = _ => throw new InvalidOperationException();

        var cut = Render<EfectoBajaEmpresas>(p => p.Add(c => c.EmpresaIds, [Guid.NewGuid()]));

        cut.Find("[role=alert]").TextContent.Should().Contain("dejará de poder entrar desde mañana");
    }

    [Fact]
    public async Task Si_cambia_la_seleccion_mientras_lee_manda_la_ultima()
    {
        var primera = new TaskCompletionSource<EfectoBajaEmpresasDto>();
        _mediador.Respuesta = _ => primera.Task;
        var cut = Render<EfectoBajaEmpresas>(p => p.Add(c => c.EmpresaIds, [Guid.NewGuid()]));
        cut.Find("[role=status]");

        _mediador.Respuesta = _ => Task.FromResult(new EfectoBajaEmpresasDto([], ["Segunda"], false, false));
        cut.Render(p => p.Add(c => c.EmpresaIds, [Guid.NewGuid()]));
        await cut.InvokeAsync(() => primera.SetResult(new EfectoBajaEmpresasDto([], ["Primera"], false, false)));

        cut.WaitForAssertion(() => cut.FindAll("li").Select(l => l.TextContent).Should().Equal("Segunda"));
    }

    private sealed class Mediador : IMediator
    {
        public Func<ObtenerEfectoBajaEmpresasQuery, Task<EfectoBajaEmpresasDto>> Respuesta { get; set; } =
            _ => Task.FromResult(new EfectoBajaEmpresasDto([], [], false, false));

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            (TResponse)(object)await Respuesta((ObtenerEfectoBajaEmpresasQuery)(object)request);

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }
}
