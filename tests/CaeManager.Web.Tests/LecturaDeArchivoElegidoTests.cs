using System.Reflection;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Subcontratas.Commands.ActualizarVerificacionExterna;
using CaeManager.Application.Subcontratas.Queries.ObtenerSupervisionSubcontrata;
using CaeManager.Domain.Common;
using CaeManager.Domain.Subcontratas;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Documentos;
using CaeManager.Web.Features.Subcontratas.Components;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>Un formulario que se cierra y se abre para otra cosa mientras lee su archivo o guarda.</summary>
public class LecturaDeArchivoElegidoTests : BunitContext
{
    private readonly PresupuestoMemoriaDocumentos _presupuesto = new(
        Microsoft.Extensions.Options.Options.Create(
            new OpcionesPresupuestoMemoriaDocumentos { MaximoBytes = 1024 * 1024, EsperaMaxima = TimeSpan.FromMilliseconds(200) }), TimeProvider.System);

    private Task<ArchivoLeido> LeerAsync(LecturaDeArchivoElegido lectura, IBrowserFile archivo)
    {
        if (Services.All(s => s.ServiceType != typeof(Microsoft.Extensions.Localization.IStringLocalizerFactory)))
            Services.AddLocalization();
        return lectura.LeerAsync(archivo, _presupuesto, Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<Recursos.TextosComunes>>());
    }

    private static TaskCompletionSource Retener() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task De_dos_elecciones_seguidas_vale_la_ultima_aunque_la_primera_termine_despues()
    {
        var lectura = new LecturaDeArchivoElegido();
        var (primera, segunda) = (Retener(), Retener());
        var leyendoPrimera = LeerAsync(lectura, new ArchivoNavegadorFalso("primera.pdf", [1]) { Retener = primera });
        var leyendoSegunda = LeerAsync(lectura, new ArchivoNavegadorFalso("segunda.pdf", [2]) { Retener = segunda });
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
        var leyendoPrimera = LeerAsync(lectura, new ArchivoNavegadorFalso("primera.pdf", [1]) { Retener = primera });
        lectura.Olvidar();
        lectura.EnCurso.Should().BeFalse("el formulario nuevo no espera por el archivo del anterior");
        var leyendoSegunda = LeerAsync(lectura, new ArchivoNavegadorFalso("segunda.pdf", [2]) { Retener = segunda });

        primera.SetResult();
        await leyendoPrimera;

        lectura.EnCurso.Should().BeTrue();
        segunda.SetResult();
        await leyendoSegunda;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Un_fallo_de_lectura_solo_se_dice_si_el_formulario_sigue_abierto(bool cerrado, bool delNavegador)
    {
        var lectura = new LecturaDeArchivoElegido();
        var retener = Retener();
        var leyendo = LeerAsync(lectura, new ArchivoNavegadorFalso("primera.pdf", [1]) { Retener = retener });
        if (cerrado) lectura.Olvidar();

        retener.SetException(delNavegador ? new InvalidOperationException("The requested file could not be read") : new IOException());
        var resultado = await leyendo;

        resultado.Vigente.Should().Be(!cerrado);
        resultado.Contenido.Should().BeNull();
        (resultado.Error is null).Should().Be(cerrado);
        lectura.EnCurso.Should().BeFalse();
        _presupuesto.Reservado.Should().Be(0);
    }

    [Fact]
    public async Task La_reserva_dura_lo_que_el_formulario_retiene_el_archivo()
    {
        var lectura = new LecturaDeArchivoElegido();
        await LeerAsync(lectura, new ArchivoNavegadorFalso("primera.pdf", new byte[1000]));
        _presupuesto.Reservado.Should().Be(1000);
        await LeerAsync(lectura, new ArchivoNavegadorFalso("segunda.pdf", new byte[400]));
        _presupuesto.Reservado.Should().Be(400, "la elección anterior ya no se retiene");

        lectura.Olvidar();

        _presupuesto.Reservado.Should().Be(0);
    }

    [Fact]
    public async Task Un_archivo_demasiado_grande_o_sin_hueco_dice_su_motivo_y_supera_a_la_lectura_anterior()
    {
        var lectura = new LecturaDeArchivoElegido();
        var retener = Retener();
        var anterior = LeerAsync(lectura, new ArchivoNavegadorFalso("anterior.pdf", [1]) { Retener = retener });
        var enorme = await LeerAsync(lectura, new ArchivoNavegadorFalso("enorme.pdf", [1]) { TamanoDeclarado = LimitesArchivoSubido.TamanoMaximoBytes + 1 });
        retener.SetResult();

        (await anterior).Vigente.Should().BeFalse();
        enorme.Error.Should().Contain("enorme.pdf").And.Contain($"{LimitesArchivoSubido.TamanoMaximoMb} MB");
        using var ocupado = await _presupuesto.ReservarAsync(1024 * 1024);
        (await LeerAsync(lectura, new ArchivoNavegadorFalso("sin-hueco.pdf", [1]))).Error
            .Should().Be(PresupuestoMemoriaAgotadoException.MensajeUsuario);
        lectura.EnCurso.Should().BeFalse();
    }

    [Fact]
    public async Task Si_la_segunda_evidencia_no_se_lee_no_se_guarda_la_primera_en_su_lugar()
    {
        var (cut, _, _) = MontarVerificacion(_ => Result.Exito(Guid.NewGuid()));
        await AbrirEditarAsync(cut, "Primera");
        Task Elegir(ArchivoNavegadorFalso archivo) => cut.InvokeAsync(() => (Task)Metodo("ManejarEvidenciaSeleccionadaAsync")
            .Invoke(cut.Instance, [new InputFileChangeEventArgs([archivo])])!);
        await Elegir(new ArchivoNavegadorFalso("primera.pdf", [1]));
        cut.Render();
        cut.Markup.Should().Contain("primera.pdf");

        await Elegir(new ArchivoNavegadorFalso("segunda.pdf", [2]) { AlAbrir = () => throw new IOException() });
        cut.Render();

        cut.Markup.Should().NotContain("primera.pdf").And.Contain("segunda.pdf");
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

    [Fact]
    public async Task La_reserva_de_la_evidencia_se_suelta_antes_de_guardar_y_al_retirar_el_formulario()
    {
        long? alGuardar = null;
        Services.AddSingleton<IPresupuestoMemoriaDocumentos>(_presupuesto);
        var (cut, _, _) = MontarVerificacion(_ =>
        {
            alGuardar = _presupuesto.Reservado;
            return Result.Fallo<Guid>(Error.Crear("Prueba.Fallo", "No se guardó."));
        });
        await AbrirEditarAsync(cut, "Primera");
        Task Elegir() => cut.InvokeAsync(() => (Task)Metodo("ManejarEvidenciaSeleccionadaAsync")
            .Invoke(cut.Instance, [new InputFileChangeEventArgs([new ArchivoNavegadorFalso("nueva.pdf", new byte[500])])])!);
        await Elegir();
        _presupuesto.Reservado.Should().Be(500);

        await GuardarAsync(cut);
        alGuardar.Should().Be(0, "el almacén reserva por su cuenta y no debe esperar a esta reserva");

        await Elegir();
        _presupuesto.Reservado.Should().Be(500);
        cut.Instance.Dispose();
        _presupuesto.Reservado.Should().Be(0);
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
