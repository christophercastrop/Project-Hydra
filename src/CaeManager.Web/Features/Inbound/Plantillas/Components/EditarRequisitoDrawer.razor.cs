using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Inbound.Requisitos.Commands.CrearEquivalenciaDocumental;
using CaeManager.Application.Inbound.Requisitos.Commands.RetirarEquivalenciaDocumental;
using CaeManager.Application.Inbound.Requisitos.Queries;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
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

    // La primera pulsación solo calcula el impacto. El aviso fijo impide anunciar «Hecho» antes de confirmar.
    private string? MensajeErrorPanel
    {
        get
        {
            var mensaje = _mensajeError;
            if (mensaje is null && EsAlta && _propio && _previa is { PerdidasConfirmadas: int perdidas } previa
                && PreviaVigente(previa))
                mensaje = Textos["ImpactoEspecifico", perdidas].Value;

            return mensaje is null ? _avisoDocumental
                : _avisoDocumental is null ? mensaje : $"{mensaje} {_avisoDocumental}";
        }
    }

    private RequisitoPlantillaDto? RequisitoEditable =>
        Visible && Plantilla.Activa && Plantilla.PuedeEditar && Requisito is { Activo: true } ? Requisito : null;

    private bool TipoPropioArchivado =>
        _documentales?.TipoRequisitoArchivado == true
        || (Requisito is { } requisito && Referencias.TiposParaAlta?.Contains(requisito.TipoDocumentoId) == false);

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
            else if (!datos.AdmiteAlta || TipoPropioArchivado || !TiposEquivalentesDisponibles.Any(t => t.Id == _tipoEquivalente))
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
            Result? resultado;
            try
            {
                using var turno = await SerieDeLecturas.TomarSiHayAsync(Serie, CancellationToken.None);
                if (apertura != _apertura)
                {
                    ToastService.Mostrar(Textos["ToastEquivalenciaNoGuardada"], TonoToast.Error);
                    return;
                }
                if (retirada is not null && datos.Activas.Contains(retirada))
                    resultado = await Mediator.Send(new RetirarEquivalenciaDocumentalCommand(retirada.Id, retirada.Version));
                else if (retirada is null && datos.AdmiteAlta && !TipoPropioArchivado && _tipoEquivalente is { } tipoId)
                    resultado = await Mediator.Send(new CrearEquivalenciaDocumentalCommand(tipoId, requisito.Id));
                else
                    return;
            }
            catch (Exception)
            {
                resultado = null;
            }

            // Ni la versión de la plantilla ni el borrador cambian al releer las equivalencias.
            if (apertura == _apertura)
                await RecargarEquivalenciasAsync();
            if (resultado?.EsExitoso == true) return;

            // El panel puede haberse cerrado también durante la relectura, o mostrar ya otro requisito.
            if (apertura != _apertura)
            {
                ToastService.Mostrar(Textos[resultado is null ? "ToastEquivalenciaIncierta" : "ToastEquivalenciaNoGuardada"], TonoToast.Error);
                return;
            }
            if (_documentales is null) return;
            if (resultado is null)
            {
                _avisoDocumental = Textos["ResultadoEquivalenciaIncierto"];
                return;
            }
            var codigo = resultado.Error.Codigo;
            _avisoDocumental = Textos[codigo == ConcurrenciaOptimista.CodigoConflicto ? "ConflictoEquivalencia"
                : codigo == EquivalenciaDocumentalErrores.YaExiste.Codigo ? "EquivalenciaDuplicada"
                : codigo == EquivalenciaDocumentalErrores.PlantillaRetirada.Codigo ? "PlantillaRetiradaAviso"
                : codigo == EquivalenciaDocumentalErrores.SobreExigenciaLegal.Codigo ? "EquivalenciasN1"
                : "ErrorGuardarEquivalencia"];
        }
        finally
        {
            _cambiandoEquivalencia = false;
        }
    }
}
