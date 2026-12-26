using System.Reflection;
using Bunit;
using CaeManager.Application.Subcontratas.Commands.ActualizarVerificacionExterna;
using CaeManager.Application.Subcontratas.Queries.ObtenerSupervisionSubcontrata;
using CaeManager.Domain.Common;
using CaeManager.Domain.Subcontratas;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Subcontratas.Components;
using CaeManager.Web.Services;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>Un formulario que se cierra y se abre para otra cosa mientras lee su archivo o guarda.</summary>
public class LecturaDeArchivoElegidoTests : BunitContext
{
    private static TaskCompletionSource Retener() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task De_dos_elecciones_seguidas_vale_la_ultima_aunque_la_primera_termine_despues()
    {
        var lectura = new LecturaDeArchivoElegido();
        var (primera, segunda) = (Retener(), Retener());
        var leyendoPrimera = lectura.LeerAsync(new ArchivoNavegadorFalso("primera.pdf", [1]) { Retener = primera }, 100);
        var leyendoSegunda = lectura.LeerAsync(new ArchivoNavegadorFalso("segunda.pdf", [2]) { Retener = segunda }, 100);
        lectura.EnCurso.Should().BeTrue();

        segunda.SetResult();
        var resultado = await leyendoSegunda;
        lectura.EnCurso.Should().BeFalse();
        primera.SetResult();

        resultado.Vigente.Should().BeTrue();
        resultado.Contenido.Should().Equal(2);
        (await leyendoPrimera).Vigente.Should().BeFalse();
    }

    [Fact]
    public async Task Una_lectura_superada_no_da_por_terminada_la_que_sigue()
    {
        var lectura = new LecturaDeArchivoElegido();
        var (primera, segunda) = (Retener(), Retener());
        var leyendoPrimera = lectura.LeerAsync(new ArchivoNavegadorFalso("primera.pdf", [1]) { Retener = primera }, 100);
        lectura.Olvidar();
        lectura.EnCurso.Should().BeFalse("el formulario nuevo no espera por el archivo del anterior");
        var leyendoSegunda = lectura.LeerAsync(new ArchivoNavegadorFalso("segunda.pdf", [2]) { Retener = segunda }, 100);

        primera.SetResult();
        await leyendoPrimera;

        lectura.EnCurso.Should().BeTrue();
        segunda.SetResult();
        await leyendoSegunda;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_fallo_de_lectura_solo_se_dice_si_el_formulario_sigue_abierto(bool cerrado)
    {
        var lectura = new LecturaDeArchivoElegido();
        var retener = Retener();
        var leyendo = lectura.LeerAsync(new ArchivoNavegadorFalso("primera.pdf", [1]) { Retener = retener }, 100);
        if (cerrado) lectura.Olvidar();

        retener.SetException(new IOException());
        var resultado = await leyendo;

        resultado.Vigente.Should().Be(!cerrado);
        resultado.Contenido.Should().BeNull();
        lectura.EnCurso.Should().BeFalse();
    }

    [Fact]
    public async Task Mientras_se_lee_la_evidencia_no_se_puede_guardar_sin_ella()
    {
        var (cut, mediador, _) = MontarVerificacion(_ => Result.Exito(Guid.NewGuid()));
        await AbrirEditarAsync(cut, "Primera");
        var retener = Retener();
        var lectura = cut.InvokeAsync(() => (Task)Metodo("ManejarEvidenciaSeleccionadaAsync")
            .Invoke(cut.Instance, [new InputFileChangeEventArgs([new ArchivoNavegadorFalso("nueva.pdf", [1, 2]) { Retener = retener }])])!);

        await GuardarAsync(cut);
        mediador.Enviadas.OfType<ActualizarVerificacionExternaSubcontrataCommand>().Should().BeEmpty();

        retener.SetResult();
        await lectura;
        await GuardarAsync(cut);
        mediador.Enviadas.OfType<ActualizarVerificacionExternaSubcontrataCommand>()
            .Should().ContainSingle().Which.EvidenciaNombreArchivo.Should().Be("nueva.pdf");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_guardado_que_termina_tarde_no_cierra_ni_ensucia_el_formulario_siguiente(bool falla)
    {
        var respuesta = new TaskCompletionSource<Result<Guid>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (cut, _, avisos) = MontarVerificacion(_ => respuesta.Task);
        await AbrirEditarAsync(cut, "Primera");
        var guardado = GuardarAsync(cut);

        await cut.InvokeAsync(cut.Instance.Descartar);
        await AbrirEditarAsync(cut, "Segunda");
        cut.FindComponent<DrawerFormulario>().Instance.Guardando.Should().BeFalse("lo que se guarda es lo del formulario anterior");
        if (falla) respuesta.SetException(new IOException());
        else respuesta.SetResult(Result.Exito(Guid.NewGuid()));
        await guardado;
        cut.Render();

        var formulario = cut.FindComponent<DrawerFormulario>().Instance;
        formulario.Visible.Should().BeTrue();
        formulario.MensajeError.Should().BeNull();
        cut.Markup.Should().Contain("Segunda");
        avisos.Mensajes.Should().ContainSingle().Which.Tono.Should().Be(falla ? TonoToast.Error : TonoToast.Exito);
    }

    private static MethodInfo Metodo(string nombre) =>
        typeof(DrawerVerificacionExternaSubcontrata).GetMethod(nombre, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static Task GuardarAsync(IRenderedComponent<DrawerVerificacionExternaSubcontrata> cut) =>
        cut.InvokeAsync(() => (Task)Metodo("GuardarAsync").Invoke(cut.Instance, null)!);

    private static Task AbrirEditarAsync(IRenderedComponent<DrawerVerificacionExternaSubcontrata> cut, string centro) =>
        cut.InvokeAsync(() => cut.Instance.AbrirEditar(
            new UltimaVerificacionDto(Guid.NewGuid(), new DateOnly(2026, 1, 1), ResultadoVerificacionExterna.Valido, null, null, true, "rea.pdf"),
            Guid.NewGuid(), centro, Guid.NewGuid(), "REA"));

    private (IRenderedComponent<DrawerVerificacionExternaSubcontrata> Cut, MediadorPorFuncion Mediador, ToastService Avisos) MontarVerificacion(
        Func<ActualizarVerificacionExternaSubcontrataCommand, object> alActualizar)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        this.ConRolDeEscritura();
        var mediador = new MediadorPorFuncion(p => p is ActualizarVerificacionExternaSubcontrataCommand comando
            ? alActualizar(comando) : throw new NotSupportedException(p.GetType().Name));
        var avisos = new ToastService();
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped(_ => avisos);
        return (Render<DrawerVerificacionExternaSubcontrata>(p => p
            .Add(x => x.SubcontrataId, Guid.NewGuid()).Add(x => x.CentrosSeleccionables, [])), mediador, avisos);
    }
}
