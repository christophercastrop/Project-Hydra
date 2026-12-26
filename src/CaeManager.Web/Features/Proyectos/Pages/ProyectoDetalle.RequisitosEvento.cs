using CaeManager.Application.Proyectos.Commands.RequisitosEvento;
using CaeManager.Application.Proyectos.Queries.RequisitosEvento;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Proyectos;
using CaeManager.Web.Components.DesignSystem;

namespace CaeManager.Web.Features.Proyectos.Pages;

/// <summary>
/// Requisitos documentales de un evento (Proyecto de tipo <see cref="TipoProyecto.Evento"/>): se listan, se añaden
/// o se quitan uno a uno, y se guardan como plantilla del Cliente empresarial para copiarlos al crear el siguiente.
/// </summary>
public partial class ProyectoDetalle
{
    private IReadOnlyList<RequisitoEventoDto> _requisitosEvento = [];
    private IReadOnlyList<TipoDocumentoListaDto> _tiposDocumentoDisponibles = [];
    private bool _errorRequisitosEvento;
    private int _cargaRequisitosEvento;

    // Solo la primera carga de cada evento: al releer tras añadir o quitar, la lista y el alta siguen a la vista.
    private bool _cargandoRequisitosEvento = true;
    private string _tipoDocumentoAAnadir = string.Empty;
    private string _nombrePlantilla = string.Empty;
    private bool _guardandoRequisito;

    private bool EsEvento => _detalle?.Tipo == TipoProyecto.Evento;

    private IEnumerable<TipoDocumentoListaDto> TiposDocumentoAnadibles =>
        // Un evento solo pide documentos de trabajador: los aporta cada participante (AnadirRequisitoEventoCommandHandler).
        _tiposDocumentoDisponibles.Where(t => t.AmbitoAplicacion == AmbitoAplicacion.Trabajador
            && _requisitosEvento.All(r => r.TipoDocumentoId != t.Id));

    // Los requisitos y lo que se estaba escribiendo son del evento anterior: no pasan al siguiente.
    private void ReiniciarRequisitosEvento()
    {
        _cargaRequisitosEvento++;
        _requisitosEvento = [];
        _cargandoRequisitosEvento = true;
        _errorRequisitosEvento = false;
        _tipoDocumentoAAnadir = string.Empty;
        _nombrePlantilla = string.Empty;
        _guardandoRequisito = false;
    }

    private async Task CargarRequisitosEventoAsync()
    {
        if (!EsEvento) return;
        var carga = ++_cargaRequisitosEvento;
        try
        {
            var requisitos = await Mediator.Send(new ObtenerRequisitosEventoQuery(ProyectoId), _cancelacion);
            if (carga != _cargaRequisitosEvento) return;
            _requisitosEvento = requisitos;
            if (_tiposDocumentoDisponibles.Count == 0)
                _tiposDocumentoDisponibles = await Mediator.Send(new ObtenerTiposDocumentoQuery(), _cancelacion);
            if (carga == _cargaRequisitosEvento)
                _errorRequisitosEvento = false;
        }
        catch (OperationCanceledException) when (_cancelacion.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (carga == _cargaRequisitosEvento)
                _errorRequisitosEvento = true;
        }
        finally
        {
            if (carga == _cargaRequisitosEvento)
                _cargandoRequisitosEvento = false;
        }
    }

    private async Task AnadirRequisitoEventoAsync()
    {
        if (!Guid.TryParse(_tipoDocumentoAAnadir, out var tipoDocumentoId)) return;
        var proyectoId = ProyectoId;
        await EjecutarRequisitoAsync(new AnadirRequisitoEventoCommand(proyectoId, tipoDocumentoId), Textos["ToastRequisitoAnadido"]);
        if (ProyectoId == proyectoId)
            _tipoDocumentoAAnadir = string.Empty;
    }

    private Task QuitarRequisitoEventoAsync(Guid tipoDocumentoId) =>
        EjecutarRequisitoAsync(new QuitarRequisitoEventoCommand(ProyectoId, tipoDocumentoId), Textos["ToastRequisitoQuitado"]);

    private async Task EjecutarRequisitoAsync(MediatR.IRequest<Domain.Common.Result> comando, string textoExito)
    {
        // Si al terminar ya se ve otro evento, el aviso sigue siendo cierto pero la lista y los botones son del nuevo.
        var proyectoId = ProyectoId;
        _guardandoRequisito = true;
        try
        {
            var resultado = await Mediator.Send(comando);
            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);
                return;
            }

            ToastService.Mostrar(textoExito, TonoToast.Exito);
            if (ProyectoId == proyectoId)
                await CargarRequisitosEventoAsync();
        }
        catch (Exception)
        {
            // El circuito no cae por un fallo de la base: se avisa y la lista se relee.
            ToastService.Mostrar(Textos["ErrorRequisitosEvento"], TonoToast.Error);
            if (ProyectoId == proyectoId)
                await CargarRequisitosEventoAsync();
        }
        finally
        {
            if (ProyectoId == proyectoId)
                _guardandoRequisito = false;
        }
    }

    private async Task GuardarPlantillaRequisitosAsync()
    {
        if (string.IsNullOrWhiteSpace(_nombrePlantilla)) return;
        var proyectoId = ProyectoId;
        _guardandoRequisito = true;
        try
        {
            var resultado = await Mediator.Send(new GuardarPlantillaRequisitosEventoCommand(proyectoId, _nombrePlantilla));
            if (resultado.EsFallido)
            {
                ToastService.MostrarError(resultado.Error);
                return;
            }

            ToastService.Mostrar(Textos["ToastPlantillaGuardada"], TonoToast.Exito);
            if (ProyectoId == proyectoId)
                _nombrePlantilla = string.Empty;
        }
        finally
        {
            if (ProyectoId == proyectoId)
                _guardandoRequisito = false;
        }
    }
}
