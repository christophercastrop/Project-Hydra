using Bunit;
using CaeManager.Application.Documentos.Commands.GuardarSelloEmpresa;
using CaeManager.Application.Documentos.Queries.ObtenerSelloEmpresa;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Empresas.Components;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// La pestaña «Sello» de Empresa (ficha 360 y panel): guardar el sello es
/// <c>GuardarSelloEmpresaCommand</c>, que <c>AutorizacionEscrituraBehavior</c> deniega al rol Consulta. A quien
/// solo lee se le enseña el sello guardado, no la zona de subida. Cada caso lleva su control positivo con un
/// rol de escritura: sin él, una zona que no se pintara a nadie daría verde.
/// </summary>
public class PestanaSelloEmpresaSoloLecturaTests : BunitContext
{
    private sealed class MediatorDelSello(SelloEmpresaDto? sello) : IMediator
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            request is ObtenerSelloEmpresaQuery
                ? Task.FromResult((TResponse)(object?)sello!)
                : throw new NotSupportedException($"Petición no esperada en el test: {request.GetType().Name}");

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    private IRenderedComponent<PestanaSelloEmpresa> Renderizar(string rol, SelloEmpresaDto? sello)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        // ZonaSoltarArchivo (la zona del sello) localiza sus textos con TextosComunes.
        Services.AddLocalization();
        this.ConRolDeEscritura(rol);
        Services.AddScoped<IMediator>(_ => new MediatorDelSello(sello));
        Services.AddScoped<ToastService>();
        return Render<PestanaSelloEmpresa>(p => p.Add(x => x.EntidadId, Guid.NewGuid()));
    }

    [Theory]
    [InlineData(Roles.Consulta, false)]
    [InlineData(Roles.GestorCae, true)]
    public void La_zona_de_subida_del_sello_solo_se_pinta_a_un_rol_con_escritura(string rol, bool sePinta)
    {
        var cut = Renderizar(rol, new SelloEmpresaDto("sellos/ibertec.png", new DateTime(2026, 9, 30, 10, 0, 0, DateTimeKind.Utc)));

        // Barrera: la pestaña cargó y enseña el sello guardado; si no, la ausencia de abajo sería verde vacío.
        cut.Find("img.firma-guardada-vista-previa").GetAttribute("alt").Should().Be("Sello de la empresa");

        cut.FindAll(".zona-soltar-archivo").Should().HaveCount(sePinta ? 1 : 0);
        cut.FindAll("input[type=file]").Should().HaveCount(sePinta ? 1 : 0);
    }

    [Theory]
    [InlineData(Roles.Consulta, false)]
    [InlineData(Roles.GestorCae, true)]
    public void Sin_sello_guardado_Consulta_ve_el_vacio_pero_no_la_zona_de_subida(string rol, bool sePinta)
    {
        var cut = Renderizar(rol, sello: null);

        cut.Markup.Should().Contain("Sin sello guardado");
        cut.FindAll("input[type=file]").Should().HaveCount(sePinta ? 1 : 0);
    }

    [Fact]
    public async Task El_sello_se_guarda_en_la_Empresa_en_la_que_se_eligio_el_archivo()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        this.ConRolDeEscritura(Roles.GestorCae);
        var mediador = new MediadorPorFuncion(p => p switch
        {
            ObtenerSelloEmpresaQuery => null,
            CaeManager.Application.Documentos.Commands.GuardarSelloEmpresa.GuardarSelloEmpresaCommand => CaeManager.Domain.Common.Result.Exito(),
            _ => throw new NotSupportedException(p.GetType().Name),
        });
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        var primera = Guid.NewGuid();
        var cut = Render<PestanaSelloEmpresa>(p => p.Add(x => x.EntidadId, primera));
        var retener = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var archivo = new ArchivoNavegadorFalso("sello.png", [1, 2, 3]) { Retener = retener };
        var subida = cut.InvokeAsync(() => (Task)typeof(PestanaSelloEmpresa).GetMethod("SubirArchivoAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(cut.Instance, [new Microsoft.AspNetCore.Components.Forms.InputFileChangeEventArgs([archivo])])!);

        cut.Render(p => p.Add(x => x.EntidadId, Guid.NewGuid()));
        retener.SetResult();
        await subida;

        mediador.Enviadas.OfType<CaeManager.Application.Documentos.Commands.GuardarSelloEmpresa.GuardarSelloEmpresaCommand>()
            .Should().ContainSingle().Which.EmpresaId.Should().Be(primera);
        mediador.Enviadas.OfType<ObtenerSelloEmpresaQuery>().Should().HaveCount(2, "una por Empresa: terminar la subida de la primera no recarga la segunda");
    }

    [Fact]
    public async Task Al_volver_a_la_Empresa_mientras_se_guarda_su_sello_se_recarga_al_terminar()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        this.ConRolDeEscritura(Roles.GestorCae);
        var primera = Guid.NewGuid();
        var guardado = false;
        Services.AddScoped<IMediator>(_ => new MediadorPorFuncion(p =>
        {
            if (p is ObtenerSelloEmpresaQuery consulta)
                return guardado && consulta.EmpresaId == primera ? new SelloEmpresaDto("clave", DateTime.UtcNow) : null;
            guardado = true;
            return CaeManager.Domain.Common.Result.Exito();
        }));
        Services.AddScoped<ToastService>();
        var cut = Render<PestanaSelloEmpresa>(p => p.Add(x => x.EntidadId, primera));
        var retener = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subida = cut.InvokeAsync(() => (Task)typeof(PestanaSelloEmpresa).GetMethod("SubirArchivoAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(cut.Instance, [new Microsoft.AspNetCore.Components.Forms.InputFileChangeEventArgs([new ArchivoNavegadorFalso("sello.png", [1]) { Retener = retener }])])!);

        cut.Render(p => p.Add(x => x.EntidadId, Guid.NewGuid()));
        cut.FindComponent<ZonaSoltarArchivo>().Instance.Cargando.Should().BeFalse("la que guarda es la otra Empresa");
        cut.Render(p => p.Add(x => x.EntidadId, primera));
        cut.Markup.Should().Contain("Sin sello guardado");
        retener.SetResult();
        await subida;
        cut.Render();

        cut.Markup.Should().Contain("Sello guardado actualmente");
    }

    /// <summary>El primero se queda leyéndose, o guardándose, mientras se va a otra Empresa, se vuelve y se elige otro archivo.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Al_volver_a_la_Empresa_y_elegir_otro_sello_el_ultimo_que_se_guarda_es_el_elegido_despues(bool elPrimeroYaSeGuardaba)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        this.ConRolDeEscritura(Roles.GestorCae);
        var primera = Guid.NewGuid();
        var lectura = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var guardado = new TaskCompletionSource<CaeManager.Domain.Common.Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var empezados = new List<byte>();
        var terminados = new List<byte>();
        async Task<CaeManager.Domain.Common.Result> GuardarAsync(byte primerByte)
        {
            empezados.Add(primerByte);
            if (primerByte == 1) await guardado.Task;
            terminados.Add(primerByte);
            return CaeManager.Domain.Common.Result.Exito();
        }

        Services.AddScoped<IMediator>(_ => new MediadorPorFuncion(p => p is GuardarSelloEmpresaCommand c ? GuardarAsync(c.ImagenOriginal[0]) : null));
        Services.AddScoped<ToastService>();
        var cut = Render<PestanaSelloEmpresa>(p => p.Add(x => x.EntidadId, primera));
        Task Elegir(byte contenido, TaskCompletionSource? retener) => cut.InvokeAsync(() => cut.FindComponent<ZonaSoltarArchivo>().Instance.OnChange.InvokeAsync(
            new Microsoft.AspNetCore.Components.Forms.InputFileChangeEventArgs([new ArchivoNavegadorFalso("sello.png", [contenido]) { Retener = retener }])));
        var subidaPrimera = Elegir(1, elPrimeroYaSeGuardaba ? null : lectura);

        cut.Render(p => p.Add(x => x.EntidadId, Guid.NewGuid()));
        cut.Render(p => p.Add(x => x.EntidadId, primera));
        var subidaSegunda = Elegir(2, null);
        guardado.SetResult(CaeManager.Domain.Common.Result.Exito());
        await subidaSegunda;
        lectura.SetResult();
        await subidaPrimera;

        empezados.Should().Equal(elPrimeroYaSeGuardaba ? [1, 2] : [2]);
        terminados.Should().Equal(empezados, "de uno en uno");
        cut.FindComponent<ZonaSoltarArchivo>().Instance.Cargando.Should().BeFalse();
    }

    [Fact]
    public async Task El_sello_de_la_Empresa_anterior_que_llega_tarde_no_se_pinta_en_la_siguiente()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        this.ConRolDeEscritura(Roles.GestorCae);
        var primera = Guid.NewGuid();
        var retenida = new TaskCompletionSource<SelloEmpresaDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Services.AddScoped<IMediator>(_ => new MediadorPorFuncion(p => p is ObtenerSelloEmpresaQuery consulta
            ? consulta.EmpresaId == primera ? retenida.Task : null : throw new NotSupportedException(p.GetType().Name)));
        Services.AddScoped<ToastService>();
        var cut = Render<PestanaSelloEmpresa>(p => p.Add(x => x.EntidadId, primera));

        cut.Render(p => p.Add(x => x.EntidadId, Guid.NewGuid()));
        retenida.SetResult(new SelloEmpresaDto("clave", DateTime.UtcNow));
        await cut.InvokeAsync(() => Task.Delay(20));

        cut.Markup.Should().Contain("Sin sello guardado");
    }
}
