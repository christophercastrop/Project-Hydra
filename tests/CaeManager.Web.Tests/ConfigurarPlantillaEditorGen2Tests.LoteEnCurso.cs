using Bunit;
using CaeManager.Application.Plantillas.Commands.ProcesarItemLoteGeneracion;
using CaeManager.Application.Plantillas.Queries.ObtenerLoteGeneracionDocumentos;
using CaeManager.Application.Plantillas.Queries.ObtenerLotesEnCursoDeVersion;
using CaeManager.Application.Plantillas.Queries.ObtenerPlantillaDocumentoVersion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plantillas;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Plantillas.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Web;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Un lote que se quedó a medias se continúa desde la versión: se generan solo sus pendientes, y salir mientras se genera
/// avisa de que se detiene.
/// </summary>
public partial class ConfigurarPlantillaEditorGen2Tests
{
    private const string ContinuarGeneracion = "Continuar la generación";
    private const string DetenerGeneracion = "Salir y detener la generación";

    /// <summary>Un lote de tres Trabajadores con el primero ya generado. Procesar un ítem lo deja generado.</summary>
    private sealed class LoteAMedias
    {
        public Guid LoteId { get; } = Guid.NewGuid();
        public Guid[] Items { get; } = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        public HashSet<Guid> Generados { get; } = [];

        /// <summary>Si está puesta, procesar un ítem espera por ella.</summary>
        public TaskCompletionSource? Procesado { get; set; }

        /// <summary>Si está puesto, el servidor rechaza cada ítem sin marcarlo.</summary>
        public Error? Rechazo { get; set; }

        public LoteAMedias() => Generados.Add(Items[0]);

        public Task<object>? Responder(object peticion) => peticion switch
        {
            ObtenerLotesEnCursoDeVersionQuery => Task.FromResult<object>((IReadOnlyList<LoteEnCursoDto>)
                [new(LoteId, new DateTime(2026, 12, 23, 9, 0, 0, DateTimeKind.Utc), 3, 2)]),
            ObtenerLoteGeneracionDocumentosQuery => Task.FromResult<object>(Result.Exito(new LoteGeneracionDocumentoDto(
                LoteId, EstadoLoteGeneracion.EnProgreso, 3, Generados.Count, 0,
                Items.Select((id, i) => new ItemGeneracionDocumentoDto(
                    id, Guid.NewGuid(), $"Trabajador {i + 1}",
                    Generados.Contains(id) ? EstadoItemGeneracion.Completado : EstadoItemGeneracion.Pendiente, null, null)).ToList()))),
            ProcesarItemLoteGeneracionCommand procesar => ProcesarAsync(procesar.ItemGeneracionDocumentoId),
            _ => null
        };

        private async Task<object> ProcesarAsync(Guid itemId)
        {
            if (Procesado is { } espera)
                await espera.Task;
            if (Rechazo is { } error)
                return Result.Fallo(error);
            Generados.Add(itemId);
            return Result.Exito();
        }
    }

    private IRenderedComponent<ConfigurarPlantilla> VersionConLoteAMedias(out LoteAMedias lote, out MediatorFalso mediador)
    {
        var enCurso = lote = new LoteAMedias();
        mediador = new MediatorFalso
        {
            Version = Result.Exito(Detalle(_versionId, estado: EstadoConfiguracionPlantilla.Confirmada)),
            Retener = enCurso.Responder
        };
        var cut = Renderizar(mediador);
        BotonOpcional(cut, ContinuarGeneracion).Should().NotBeNull("la versión tiene un lote con documentos por generar");
        return cut;
    }

    private static IEnumerable<Guid> Procesados(MediatorFalso mediador) =>
        mediador.Enviadas.OfType<ProcesarItemLoteGeneracionCommand>().Select(p => p.ItemGeneracionDocumentoId);

    [Fact]
    public async Task Continuar_la_generacion_procesa_solo_los_pendientes_del_lote()
    {
        var cut = VersionConLoteAMedias(out var lote, out var mediador);
        cut.Find("[data-testid='lote-en-curso']").TextContent.Should().Contain("23/12/2026 10:00").And.Contain("2 de 3");

        await Boton(cut, ContinuarGeneracion).ClickAsync(new MouseEventArgs());

        Procesados(mediador).Should().Equal(lote.Items[1], lote.Items[2]);
        cut.Find(".editor-plantilla-progreso-lote p").TextContent.Should().StartWith("3 generado(s)");
        cut.FindAll(".editor-plantilla-progreso-item").Should().HaveCount(3).And.OnlyContain(i => i.TextContent.Contains("Generado"));
        BotonOpcional(cut, ContinuarGeneracion).Should().BeNull("ya no queda nada por generar");
        await cut.SalirYComprobarQueNoPreguntaAsync(Navegacion, "el lote terminó y no se ha escrito nada");
    }

    [Fact]
    public async Task Si_el_servidor_rechaza_los_pendientes_no_se_dice_que_el_lote_ha_terminado()
    {
        var cut = VersionConLoteAMedias(out var lote, out _);
        lote.Rechazo = Error.Crear("Plantilla.ItemNoEncontrado", "No encontramos este elemento del lote.");

        await Boton(cut, ContinuarGeneracion).ClickAsync(new MouseEventArgs());

        var aviso = Toasts.Mensajes.Should().ContainSingle().Subject;
        aviso.Tono.Should().Be(TonoToast.Error);
        aviso.Mensaje.Should().Be("Faltan 2 de 3 documentos por generar. No encontramos este elemento del lote.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_el_lote_detenido_por_un_cambio_de_version_que_no_carga_ya_no_se_avisa_al_salir(bool vueltaAlAlta)
    {
        var cut = VersionConLoteAMedias(out var lote, out var mediador);
        lote.Procesado = new TaskCompletionSource();
        var generacion = Boton(cut, ContinuarGeneracion).ClickAsync(new MouseEventArgs());

        mediador.Retener = p => p is ObtenerPlantillaDocumentoVersionQuery
            ? Task.FromException<object>(new InvalidOperationException("fallo simulado"))
            : lote.Responder(p);
        cut.Render(p => p.Add(c => c.PlantillaDocumentoVersionId, vueltaAlAlta ? null : Guid.NewGuid()));
        await cut.InvokeAsync(() => lote.Procesado.SetResult());
        await generacion;

        await cut.SalirYComprobarQueNoPreguntaAsync(Navegacion, "la generación ya se detuvo");
    }

    [Fact]
    public async Task Salir_mientras_se_genera_el_lote_avisa_de_que_se_detiene()
    {
        var cut = VersionConLoteAMedias(out var lote, out _);
        lote.Procesado = new TaskCompletionSource();
        var generacion = Boton(cut, ContinuarGeneracion).ClickAsync(new MouseEventArgs());
        var origen = Navegacion.Uri;

        await cut.InvokeAsync(() => Navegacion.NavigateTo(AvisoCambiosSinGuardarPrueba.DestinoFuera));

        Navegacion.Uri.Should().Be(origen, "la generación está en marcha");
        BotonOpcional(cut, DetenerGeneracion).Should().NotBeNull();
        cut.Markup.Should().Contain("la generación se detiene");
        await cut.InvokeAsync(() => lote.Procesado.SetResult());
        await generacion;
    }

    [Fact]
    public async Task Al_cargar_otra_version_la_generacion_se_detiene_y_lo_que_falta_queda_pendiente()
    {
        var cut = VersionConLoteAMedias(out var lote, out var mediador);
        lote.Procesado = new TaskCompletionSource();
        var generacion = Boton(cut, ContinuarGeneracion).ClickAsync(new MouseEventArgs());

        cut.Render(p => p.Add(c => c.PlantillaDocumentoVersionId, Guid.NewGuid()));
        cut.WaitForAssertion(() => cut.Markup.Should().NotContain("aria-busy=\"true\""));
        await cut.InvokeAsync(() => lote.Procesado.SetResult());
        await generacion;

        Procesados(mediador).Should().Equal([lote.Items[1]], "el tercero no llega a pedirse");
        cut.FindAll(".editor-plantilla-progreso-lote").Should().BeEmpty("el progreso era de la versión anterior");
    }
}
