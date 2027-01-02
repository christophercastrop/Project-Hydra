using System.Reflection;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Cumplimiento;
using CaeManager.Application.DocumentosIa;
using CaeManager.Application.DocumentosIa.Common;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Application.Plantillas.Commands.AgregarVersionPlantilla;
using CaeManager.Application.Plantillas.Commands.DetectarCamposPlantilla;
using CaeManager.Application.Tests;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Plantillas;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Plantillas.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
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
        mediador.Veces<DetectarCamposPlantillaCommand>().Should().Be(0);
        _presupuesto.Reservado.Should().Be(0);
    }

    /// <summary>Pasarse de tiempo depende también de lo ocupado que esté el servidor: no se da el archivo por dañado.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_abrirla_pasa_de_los_limites_se_puede_reintentar_o_poner_otro_archivo(bool alMedir)
    {
        if (alMedir)
            _medidor.Fallo = Error.Crear(ErroresPlantillaPdf.TiempoAgotado, ErroresPlantillaPdf.MensajeTiempoAgotado);
        else
            _rasterizador.Agotado = true;
        var cut = Renderizar(new MediatorFalso { Version = Result.Exito(Detalle(_versionId)) });

        cut.Find("[role='alert']").TextContent.Should().Contain("límite de tiempo o de memoria").And.NotContain("dañado");
        cut.FindAll("#configurar-plantilla-sustituir").Should().ContainSingle();
        _presupuesto.Reservado.Should().Be(0);

        _medidor.Fallo = null;
        _rasterizador.Agotado = false;
        await BotonOpcional(cut, "Reintentar")!.ClickAsync(new());

        cut.WaitForAssertion(() => cut.FindAll(".editor-plantilla-layout").Should().ContainSingle());
    }

    [Fact]
    public async Task Sustituir_el_archivo_de_una_plantilla_ilegible_crea_una_version_y_la_abre()
    {
        _medidor.Fallo = PdfIlegible;
        long reservadoAlGuardar = -1;
        var almacenamiento = new AlmacenamientoFalso { AlGuardar = () => reservadoAlGuardar = _presupuesto.Reservado };
        var (mediador, versiones) = ConSustitucion(new MedidorFalso(), almacenamiento);
        var detalle = mediador.Version.Valor;
        var cut = Renderizar(mediador);

        var archivo = PdfDeUnaPagina();
        await SustituirAsync(cut, new ArchivoNavegadorFalso("nuevo.pdf", archivo));

        var comando = mediador.Enviadas.OfType<AgregarVersionPlantillaCommand>().Should().ContainSingle().Subject;
        comando.PlantillaDocumentoId.Should().Be(detalle.PlantillaDocumentoId);
        comando.Contenido.Should().Equal(archivo);
        reservadoAlGuardar.Should().Be(0, "el guardado reserva por su cuenta y esperaría a esta misma página");
        var nueva = versiones.Lista.Should().ContainSingle().Which.Id;
        Navegacion.Uri.Should().EndWith($"/plantillas/{nueva}/editar");
    }

    private (MediatorFalso, PlantillaDocumentoVersionRepositorioFalso) ConSustitucion(MedidorFalso medidor, AlmacenamientoFalso almacenamiento)
    {
        var plantilla = new PlantillaDocumento(OrigenPlantilla.Externa, "Ficha", AmbitoAplicacion.Trabajador, FormatoOrigenPlantilla.PdfConCampos, Guid.NewGuid());
        var plantillas = new PlantillaDocumentoRepositorioFalso();
        plantillas.Agregar(plantilla);
        var versiones = new PlantillaDocumentoVersionRepositorioFalso();
        var guardado = new GuardadoConApunte(almacenamiento,
            new TenantActualFijoFalso(almacenamiento.TenantPropietarioId), new RegistroArchivosPendientesFalso());
        var handler = new AgregarVersionPlantillaCommandHandler(plantillas, versiones, guardado, medidor,
            new AlcanceDatosServiceFalso(), new UnitOfWorkFalso(), NullLogger<AgregarVersionPlantillaCommandHandler>.Instance);
        async Task<object> Agregar(AgregarVersionPlantillaCommand comando) => await handler.Handle(comando, CancellationToken.None);
        return (new MediatorFalso
        {
            Version = Result.Exito(Detalle(_versionId) with { PlantillaDocumentoId = plantilla.Id }),
            Retener = p => p is AgregarVersionPlantillaCommand comando ? Agregar(comando) : null
        }, versiones);
    }

    [Fact]
    public async Task La_sustitucion_retiene_el_PDF_hasta_que_termina_la_medicion_pendiente()
    {
        var fin = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _medidor.Fallo = Error.Crear(ErroresPlantillaPdf.TiempoAgotado, ErroresPlantillaPdf.MensajeTiempoAgotado);
        var medidor = new MedidorFalso { Excepcion = new EntradaPdfRetenidaException(fin.Task) };
        var (mediador, versiones) = ConSustitucion(medidor, new AlmacenamientoFalso());
        var cut = Renderizar(mediador);
        BotonOpcional(cut, "Reintentar").Should().NotBeNull();
        _presupuesto.Reservado.Should().Be(0);
        var archivo = PdfDeUnaPagina();
        try
        {
            await SustituirAsync(cut, new ArchivoNavegadorFalso("nuevo.pdf", archivo));
            mediador.Veces<AgregarVersionPlantillaCommand>().Should().Be(1);
            versiones.Lista.Should().BeEmpty();
            _presupuesto.Reservado.Should().Be(archivo.Length);
        }
        finally
        {
            fin.TrySetResult(true);
        }

        await ComprobarDevolucionAsync();
    }

    [Fact]
    public async Task Cerrar_el_editor_visual_sin_candidatos_no_libera_el_PDF_si_sigue_la_deteccion()
    {
        var fin = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var router = new DeteccionPendiente(fin.Task);
        var contexto = new PlantillasQueryContextFalso();
        var plantilla = new PlantillaDocumento(OrigenPlantilla.Externa, "Ficha", AmbitoAplicacion.Trabajador, FormatoOrigenPlantilla.PdfVisual, Guid.NewGuid());
        var version = new PlantillaDocumentoVersion(plantilla.Id, 1, "plantilla.pdf", new string('a', 64));
        contexto.ListaPlantillasDocumento.Add(plantilla);
        contexto.ListaPlantillasDocumentoVersion.Add(version);
        var handler = new DetectarCamposPlantillaCommandHandler(router, router, contexto,
            Options.Create(new DeteccionPreviaDocumentoOptions { Activa = true }), router, router, new AlcanceDatosServiceFalso());
        async Task<object> Detectar(DetectarCamposPlantillaCommand comando) => await handler.Handle(comando, CancellationToken.None);
        var mediador = new MediatorFalso
        {
            Version = Result.Exito(Detalle(version.Id, estado: EstadoConfiguracionPlantilla.Borrador,
                formato: FormatoOrigenPlantilla.PdfVisual, elementos: []) with
            { PlantillaDocumentoId = plantilla.Id }),
            Retener = p => p is DetectarCamposPlantillaCommand comando ? Detectar(comando) : null
        };
        try
        {
            var cut = Renderizar(mediador, version.Id);
            cut.WaitForAssertion(() => cut.FindAll(".editor-plantilla-layout").Should().ContainSingle());
            router.Bytes.Should().BePositive();
            await cut.Instance.DisposeAsync();
            _presupuesto.Reservado.Should().Be(router.Bytes * (long)LecturaAlmacenadaParaAnalisis.FactorMemoriaAnalisis);
        }
        finally
        {
            fin.TrySetResult(true);
        }

        await ComprobarDevolucionAsync();
    }

    private sealed class DeteccionPendiente(Task<bool> fin) : IDocumentAIRouterService, ITenantActual,
        IInstruccionTratamientoIaService, IExtractorCamposAcroFormService
    {
        public Guid? TenantId { get; } = Guid.NewGuid();
        public int Bytes { get; private set; }

        public Task<bool> EstaHabilitadaAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<Result<IReadOnlyList<CampoAcroFormDetectado>>> ExtraerAsync(
            byte[] pdfOriginal, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<Result<ExtraccionEstructuradaDto>> ProcesarAsync(byte[] contenido, string nombreArchivo,
            string tipoEsperado, Guid? documentoId = null, CancellationToken cancellationToken = default, bool usarCache = true)
        {
            Bytes = contenido.Length;
            return Task.FromException<Result<ExtraccionEstructuradaDto>>(new EntradaPdfRetenidaException(fin));
        }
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
        await ComprobarDevolucionAsync();
    }

    private async Task ComprobarDevolucionAsync()
    {
        // La devolución no repinta la página: se espera al presupuesto.
        for (var i = 0; i < 200 && _presupuesto.Reservado != 0; i++)
            await Task.Delay(25);
        _presupuesto.Reservado.Should().Be(0);
    }
}
