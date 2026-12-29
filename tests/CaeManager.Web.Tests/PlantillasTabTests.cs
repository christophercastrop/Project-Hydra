using Bunit;
using CaeManager.Application.Plantillas.Commands.AgregarVersionPlantilla;
using CaeManager.Application.Plantillas.Queries.ObtenerDocumentosGenerados;
using CaeManager.Application.Plantillas.Queries.ObtenerPlantillasDocumento;
using CaeManager.Application.Plantillas.Queries.ObtenerTotalDocumentosGeneradosConAvisos;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plantillas;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Documentos.Components;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// El badge de la pestaña "Generados" es el punto donde se observó el
/// defecto 2026-09-08: <see cref="DocumentosGeneradosPanel"/> notificaba el
/// total YA filtrado de su tabla, y ese número aterrizaba tal cual en el
/// texto de la pestaña. <c>DocumentosGeneradosPanelContadorAvisosTests</c>
/// prueba el panel aislado (qué notifica); este arnés prueba lo que el
/// usuario ve de verdad en la pestaña — un doble que ignorase el conteo
/// real de <see cref="ObtenerTotalDocumentosGeneradosConAvisosQuery"/>
/// pasaría inadvertido en el otro test.
/// </summary>
public class PlantillasTabTests : BunitContext
{
    private sealed class MediatorFalso(int avisosPendientes) : IMediator
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            Task.FromResult((TResponse)(object)(request switch
            {
                ObtenerPlantillasDocumentoQuery => (object)(IReadOnlyList<PlantillaDocumentoListaDto>)[],
                ObtenerTrabajadoresParaSelectorQuery => (IReadOnlyList<TrabajadorSelectorDto>)[],
                ObtenerTotalDocumentosGeneradosConAvisosQuery => avisosPendientes,
                ObtenerDocumentosGeneradosQuery => (IReadOnlyList<DocumentoGeneradoListaDto>)[],
                _ => throw new NotSupportedException($"Consulta no prevista en este test: {request.GetType().Name}.")
            }));

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            Task.CompletedTask;

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            Task.FromResult<object?>(null);

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    /// <summary>Entra en la pestaña "Generados" — es donde vive <see cref="DocumentosGeneradosPanel"/>, que dispara la consulta del total de avisos.</summary>
    private IRenderedComponent<PlantillasTab> RenderizarEnGenerados(int avisosPendientes)
    {
        this.ConRolDeEscritura();
        Services.AddLocalization();
        Services.AddScoped<IMediator>(_ => new MediatorFalso(avisosPendientes));
        Services.AddScoped<ToastService>();

        var cut = Render<PlantillasTab>();
        cut.FindAll(".segmentado-opcion")[1].Click();
        return cut;
    }

    [Fact]
    public void Con_avisos_pendientes_la_pestana_los_muestra_en_su_etiqueta()
    {
        var cut = RenderizarEnGenerados(avisosPendientes: 3);

        cut.FindAll(".segmentado-opcion")[1].TextContent.Trim().Should().Be("Generados (3 con avisos)");
    }

    [Fact]
    public void Sin_avisos_pendientes_la_pestana_no_pinta_un_cero()
    {
        var cut = RenderizarEnGenerados(avisosPendientes: 0);

        cut.FindAll(".segmentado-opcion")[1].TextContent.Trim().Should().Be("Generados",
            "sin nada que revisar, un «(0 con avisos)» junto al tab lee como alarma vacía");
    }

    [Fact]
    public async Task El_PDF_de_una_version_no_pasa_a_la_plantilla_que_se_abre_despues()
    {
        this.ConRolDeEscritura();
        Services.AddLocalization();
        Services.AddScoped<IMediator>(_ => new MediatorFalso(0));
        Services.AddScoped<ToastService>();
        JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = Render<PlantillasTab>();
        object? Llamar(string metodo, params object?[] args) => typeof(PlantillasTab)
            .GetMethod(metodo, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(cut.Instance, args);
        await cut.InvokeAsync(() => Llamar("AbrirModalNuevaVersion", Guid.NewGuid(), "Primera"));
        var retener = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var archivo = new ArchivoNavegadorFalso("primera.pdf", [1, 2, 3]) { Retener = retener };
        var lectura = cut.InvokeAsync(() => (Task)typeof(PlantillasTab).GetMethod("ManejarArchivoNuevaVersionAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(cut.Instance, [new Microsoft.AspNetCore.Components.Forms.InputFileChangeEventArgs([archivo])])!);

        await cut.InvokeAsync(() => { Llamar("CerrarModalNuevaVersion", false); Llamar("AbrirModalNuevaVersion", Guid.NewGuid(), "Segunda"); });
        retener.SetResult();
        await lectura;
        cut.Render();

        cut.Markup.Should().Contain("Segunda").And.NotContain("primera.pdf");
    }

    [Fact]
    public Task Un_pdf_rechazado_que_se_puede_reintentar_sigue_ocupando_presupuesto() =>
        ComprobarPresupuestoTrasRechazoAsync(desechar: false);

    [Fact]
    public Task Al_desechar_la_pestana_durante_la_subida_el_rechazo_no_vuelve_a_reservar_memoria() =>
        ComprobarPresupuestoTrasRechazoAsync(desechar: true);

    private async Task ComprobarPresupuestoTrasRechazoAsync(bool desechar)
    {
        this.ConRolDeEscritura();
        Services.AddLocalization();
        var respuesta = new TaskCompletionSource<Result<AgregarVersionPlantillaResultadoDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        Services.AddScoped<IMediator>(_ => new MediadorPorFuncion(p => p switch
        {
            AgregarVersionPlantillaCommand => respuesta.Task,
            ObtenerPlantillasDocumentoQuery => new List<PlantillaDocumentoListaDto>(),
            _ => 0,
        }));
        Services.AddScoped<ToastService>();
        JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = Render<PlantillasTab>();
        const System.Reflection.BindingFlags privados = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        object? Llamar(string metodo, params object?[] args) => typeof(PlantillasTab).GetMethod(metodo, privados)!.Invoke(cut.Instance, args);
        await cut.InvokeAsync(() => Llamar("AbrirModalNuevaVersion", Guid.NewGuid(), "Primera"));
        await cut.InvokeAsync(() => (Task)Llamar("ManejarArchivoNuevaVersionAsync",
            new Microsoft.AspNetCore.Components.Forms.InputFileChangeEventArgs([new ArchivoNavegadorFalso("primera.pdf", [1])]))!);
        var presupuesto = (CaeManager.Application.Common.PresupuestoMemoriaDocumentos)Services.GetRequiredService<CaeManager.Application.Common.IPresupuestoMemoriaDocumentos>();
        presupuesto.Reservado.Should().Be(1);
        var subida = cut.InvokeAsync(() => (Task)Llamar("SubirNuevaVersionAsync")!);
        presupuesto.Reservado.Should().Be(0, "el almacén reserva por su cuenta y no debe esperar a esta reserva");
        if (desechar)
            await cut.InvokeAsync(() => cut.Instance.Dispose());
        else
            cut.WaitForAssertion(() => cut.Find("#plantillas-pdf-nueva-version").HasAttribute("disabled").Should().BeTrue());
        respuesta.SetResult(Result.Fallo<AgregarVersionPlantillaResultadoDto>(Error.Crear("Pdf.Rechazado", "PDF rechazado")));
        await subida;
        if (desechar)
        {
            presupuesto.Reservado.Should().Be(0, "la pestaña desechada no podrá liberar una nueva reserva");
            return;
        }
        presupuesto.TryReservar(presupuesto.Maximo, out var otroCircuito).Should().BeFalse(
            "la memoria del PDF rechazado sigue ocupada hasta que se descarte la selección");
        otroCircuito.Dispose();
        presupuesto.Reservado.Should().Be(1);
        await cut.InvokeAsync(() => Llamar("CerrarModalNuevaVersion", false));
        presupuesto.Reservado.Should().Be(0);
    }

    [Fact]
    public async Task La_subida_que_termina_con_otra_plantilla_delante_no_la_cierra_ni_navega()
    {
        this.ConRolDeEscritura();
        Services.AddLocalization();
        var respuesta = new TaskCompletionSource<Result<AgregarVersionPlantillaResultadoDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        Services.AddScoped<IMediator>(_ => new MediadorPorFuncion(p => p switch
        {
            AgregarVersionPlantillaCommand => respuesta.Task,
            ObtenerPlantillasDocumentoQuery => new List<PlantillaDocumentoListaDto>(),
            _ => 0,
        }));
        Services.AddScoped<ToastService>();
        JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = Render<PlantillasTab>();
        const System.Reflection.BindingFlags privados = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        object? Llamar(string metodo, params object?[] args) => typeof(PlantillasTab).GetMethod(metodo, privados)!.Invoke(cut.Instance, args);
        await cut.InvokeAsync(() => Llamar("AbrirModalNuevaVersion", Guid.NewGuid(), "Primera"));
        await cut.InvokeAsync(() => (Task)Llamar("ManejarArchivoNuevaVersionAsync",
            new Microsoft.AspNetCore.Components.Forms.InputFileChangeEventArgs([new ArchivoNavegadorFalso("primera.pdf", [1])]))!);
        var presupuesto = (CaeManager.Application.Common.PresupuestoMemoriaDocumentos)Services.GetRequiredService<CaeManager.Application.Common.IPresupuestoMemoriaDocumentos>();
        presupuesto.Reservado.Should().Be(1);
        var subida = cut.InvokeAsync(() => (Task)Llamar("SubirNuevaVersionAsync")!);
        presupuesto.Reservado.Should().Be(0, "el almacén reserva por su cuenta y no debe esperar a esta reserva");

        await cut.InvokeAsync(() => { Llamar("CerrarModalNuevaVersion", false); Llamar("AbrirModalNuevaVersion", Guid.NewGuid(), "Segunda"); });
        respuesta.SetResult(Result.Exito(new AgregarVersionPlantillaResultadoDto(Guid.NewGuid(), false)));
        await subida;
        cut.Render();

        var modales = cut.FindComponents<ModalFormulario>().Select(m => (m.Instance.Titulo, m.Instance.Visible)).ToList();
        modales.Should().ContainSingle(m => m.Visible).Which.Titulo.Should().Contain("Segunda");
        cut.Markup.Should().Contain("Segunda");
        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Which.Mensaje.Should().Contain("Primera");
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri.Should().NotContain("/editar");
    }
}
