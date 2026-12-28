using System.Reflection;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Application.Plantillas.Commands.AgregarVersionPlantilla;
using CaeManager.Application.Plantillas.Queries.DetectarCamposPlantilla;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plantillas;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Plantillas.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Forms;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>Una plantilla ya guardada cuyo PDF no se puede abrir: se dice, no se insiste y se puede seguir con otro archivo.</summary>
public partial class ConfigurarPlantillaEditorGen2Tests
{
    private static readonly Error PdfIlegible = Error.Crear(ErroresPlantillaPdf.ArchivoNoValido, ErroresPlantillaPdf.MensajeArchivoNoValido);

    private static Task SustituirAsync(IRenderedComponent<ConfigurarPlantilla> cut, ArchivoNavegadorFalso archivo)
    {
        var manejador = typeof(ConfigurarPlantilla).GetMethod("SustituirArchivoAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return cut.InvokeAsync(() => (Task)manejador.Invoke(cut.Instance, [new InputFileChangeEventArgs([archivo])])!);
    }

    [Theory]
    [InlineData(EstadoConfiguracionPlantilla.Borrador)]
    [InlineData(EstadoConfiguracionPlantilla.Confirmada)]
    public void Una_plantilla_guardada_que_no_se_puede_abrir_lo_dice_y_pide_otro_archivo_sin_volver_a_intentarlo(EstadoConfiguracionPlantilla estado)
    {
        _medidor.Fallo = PdfIlegible;
        var mediador = new MediatorFalso { Version = Result.Exito(Detalle(_versionId, estado: estado, elementos: [])) };

        var cut = Renderizar(mediador);

        cut.Find("[role='alert']").TextContent.Should().Contain("No podemos abrir el PDF de esta plantilla");
        cut.FindAll("#configurar-plantilla-sustituir").Should().ContainSingle();
        cut.FindAll(".editor-plantilla-layout").Should().BeEmpty("sin páginas no hay nada que editar ni que generar");
        BotonOpcional(cut, "Reintentar").Should().BeNull("abrirlo otra vez daría lo mismo");
        mediador.Veces<DetectarCamposPlantillaQuery>().Should().Be(0);
        _presupuesto.Reservado.Should().Be(0);
    }

    [Fact]
    public async Task Sustituir_el_archivo_de_una_plantilla_ilegible_crea_una_version_y_la_abre()
    {
        _medidor.Fallo = PdfIlegible;
        var nueva = Guid.NewGuid();
        var detalle = Detalle(_versionId);
        long reservadoAlGuardar = -1;
        var mediador = new MediatorFalso { Version = Result.Exito(detalle) };
        mediador.Retener = peticion =>
        {
            if (peticion is not AgregarVersionPlantillaCommand)
                return null;
            reservadoAlGuardar = _presupuesto.Reservado;
            return Task.FromResult<object>(Result.Exito(new AgregarVersionPlantillaResultadoDto(nueva, false)));
        };
        var cut = Renderizar(mediador);

        var archivo = PdfDeUnaPagina();
        await SustituirAsync(cut, new ArchivoNavegadorFalso("nuevo.pdf", archivo));

        var comando = mediador.Enviadas.OfType<AgregarVersionPlantillaCommand>().Should().ContainSingle().Subject;
        comando.PlantillaDocumentoId.Should().Be(detalle.PlantillaDocumentoId);
        comando.Contenido.Should().Equal(archivo);
        reservadoAlGuardar.Should().Be(0, "el guardado reserva por su cuenta y esperaría a esta misma página");
        Navegacion.Uri.Should().EndWith($"/plantillas/{nueva}/editar");
    }

    [Fact]
    public async Task Si_el_archivo_nuevo_tampoco_se_puede_abrir_se_avisa_y_se_puede_probar_con_otro()
    {
        _medidor.Fallo = PdfIlegible;
        var mediador = new MediatorFalso
        {
            Version = Result.Exito(Detalle(_versionId)),
            Retener = peticion => peticion is AgregarVersionPlantillaCommand
                ? Task.FromResult<object>(Result.Fallo<AgregarVersionPlantillaResultadoDto>(PdfIlegible))
                : null,
        };
        var cut = Renderizar(mediador);
        var antes = Navegacion.Uri;

        await SustituirAsync(cut, Pdf("otro-malo.pdf"));

        Navegacion.Uri.Should().Be(antes);
        Toasts.Mensajes.Should().ContainSingle().Which.Tono.Should().Be(TonoToast.Error);
        cut.Render();
        cut.Find("#configurar-plantilla-sustituir").HasAttribute("disabled").Should().BeFalse();
    }

    /// <summary>Sin turno no es un PDF dañado: se ofrece repetir y no se invita a sustituir un archivo que está bien.</summary>
    [Fact]
    public void Sin_turno_para_abrir_el_PDF_se_ofrece_reintentar_y_no_sustituir()
    {
        _medidor.Excepcion = new PresupuestoMemoriaAgotadoException();

        var cut = Renderizar(new MediatorFalso { Version = Result.Exito(Detalle(_versionId)) });

        BotonOpcional(cut, "Reintentar").Should().NotBeNull();
        cut.FindAll("#configurar-plantilla-sustituir").Should().BeEmpty();
        _presupuesto.Reservado.Should().Be(0);
    }

    /// <summary>El proceso puede seguir con el PDF: devolver lo reservado dejaría sitio para otro que ya no cabe.</summary>
    [Fact]
    public async Task Si_no_consta_que_terminara_el_proceso_lo_reservado_se_devuelve_solo_cuando_consta()
    {
        var terminacion = new TaskCompletionSource<bool>();
        _medidor.Excepcion = new EntradaPdfRetenidaException(terminacion.Task);

        var cut = Renderizar(new MediatorFalso { Version = Result.Exito(Detalle(_versionId)) });

        BotonOpcional(cut, "Reintentar").Should().NotBeNull();
        _presupuesto.Reservado.Should().BePositive();

        terminacion.SetResult(true);
        // La devolución no repinta la página: se espera al presupuesto.
        for (var i = 0; i < 200 && _presupuesto.Reservado != 0; i++)
            await Task.Delay(25);
        _presupuesto.Reservado.Should().Be(0);
    }
}
