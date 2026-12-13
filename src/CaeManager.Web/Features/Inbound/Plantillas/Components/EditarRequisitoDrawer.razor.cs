using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Inbound.Requisitos.Commands.CrearEquivalenciaDocumental;
using CaeManager.Application.Inbound.Requisitos.Commands.RetirarEquivalenciaDocumental;
using CaeManager.Application.Inbound.Requisitos.Queries;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Web.Services;

namespace CaeManager.Web.Features.Inbound.Plantillas.Components;

public partial class EditarRequisitoDrawer
{
    private int _apertura;
    private EquivalenciasDocumentalesDto? _documentales;
    private Guid? _tipoEquivalente;
    private string? _avisoDocumental;
    private bool _cambiandoEquivalencia;
    private bool EscrituraEnCurso => _guardando || _cambiandoEquivalencia;

    private RequisitoPlantillaDto? RequisitoEditable =>
        Visible && Plantilla.Activa && Plantilla.PuedeEditar && Requisito is { Activo: true } ? Requisito : null;

    private IEnumerable<TipoDocumentoListaDto> TiposEquivalentesDisponibles =>
        Referencias.Tipos.Values.Where(Referencias.AdmiteAlta)
            .Where(t => t.Id != Requisito?.TipoDocumentoId && PlantillaRequisitosUi.EntidadDe(t.AmbitoAplicacion) == Requisito?.Entidad
                && _documentales?.Activas.Any(e => e.TipoDocumentoId == t.Id) == false)
            .OrderBy(t => t.Nombre, StringComparer.CurrentCultureIgnoreCase);

    private void ElegirEquivalente(string valor) =>
        _tipoEquivalente = Guid.TryParse(valor, out var id) && TiposEquivalentesDisponibles.Any(t => t.Id == id) ? id : null;

    private async Task RecargarEquivalenciasAsync()
    {
        if (RequisitoEditable is not { } requisito) return;
        var apertura = _apertura;
        _documentales = null;
        _avisoDocumental = null;
        StateHasChanged();
        try
        {
            using var turno = await SerieDeLecturas.TomarSiHayAsync(Serie, CancellationToken.None);
            var datos = await Mediator.Send(new ObtenerEquivalenciasDocumentalesQuery(requisito.Id));
            if (apertura != _apertura) return;
            _documentales = datos;
            if (datos is null)
                _avisoDocumental = Textos["RequisitoNoDisponible"];
            else if (!datos.AdmiteAlta || !TiposEquivalentesDisponibles.Any(t => t.Id == _tipoEquivalente))
                _tipoEquivalente = null;
        }
        catch (Exception)
        {
            if (apertura == _apertura)
                _avisoDocumental = Textos["ErrorLeerEquivalencias"];
        }
    }

    private async Task CambiarEquivalenciaAsync(EquivalenciaDocumentalDto? retirada)
    {
        if (EscrituraEnCurso || RequisitoEditable is not { } requisito || _documentales is not { PuedeEditar: true } datos)
            return;

        var apertura = _apertura;
        _cambiandoEquivalencia = true;
        try
        {
            Result resultado;
            using (await SerieDeLecturas.TomarSiHayAsync(Serie, CancellationToken.None))
            {
                if (apertura != _apertura) return;
                if (retirada is not null && datos.Activas.Contains(retirada))
                    resultado = await Mediator.Send(new RetirarEquivalenciaDocumentalCommand(retirada.Id, retirada.Version));
                else if (retirada is null && datos.AdmiteAlta && _tipoEquivalente is { } tipoId)
                    resultado = await Mediator.Send(new CrearEquivalenciaDocumentalCommand(tipoId, requisito.Id));
                else
                    return;
            }

            // Ni la versión de la plantilla ni el borrador cambian al releer las equivalencias.
            if (apertura != _apertura) return;
            await RecargarEquivalenciasAsync();
            if (apertura != _apertura || _documentales is null || resultado.EsExitoso) return;
            var codigo = resultado.Error.Codigo;
            _avisoDocumental = Textos[codigo == ConcurrenciaOptimista.CodigoConflicto ? "ConflictoEquivalencia"
                : codigo == EquivalenciaDocumentalErrores.YaExiste.Codigo ? "EquivalenciaDuplicada"
                : codigo == EquivalenciaDocumentalErrores.PlantillaRetirada.Codigo ? "PlantillaRetiradaAviso"
                : codigo == EquivalenciaDocumentalErrores.SobreExigenciaLegal.Codigo ? "EquivalenciasN1"
                : "ErrorGuardarEquivalencia"];
        }
        catch (Exception)
        {
            if (apertura != _apertura) return;
            await RecargarEquivalenciasAsync();
            if (apertura == _apertura && _documentales is not null)
                _avisoDocumental = Textos["ResultadoEquivalenciaIncierto"];
        }
        finally
        {
            _cambiandoEquivalencia = false;
        }
    }
}
