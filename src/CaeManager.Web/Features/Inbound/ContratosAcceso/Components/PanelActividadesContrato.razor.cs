using CaeManager.Application.Common;
using CaeManager.Application.Inbound.CatalogoBase.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActividadesContrato;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Components.DesignSystem;
using MediatR;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos
{
    public sealed class TextosActividadesContrato;
}

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Components
{
    public partial class PanelActividadesContrato : IDisposable
    {
        private enum Accion { Anadir, Retirar, Anular }

        [Parameter, EditorRequired] public ContratoAccesoDto Contrato { get; set; } = default!;
        [Parameter] public bool PuedeEscribir { get; set; }
        [Parameter] public bool DialogoCabeceraAbierto { get; set; }
        [Parameter] public EventCallback<Guid> AlActualizar { get; set; }
        [Parameter] public EventCallback<Guid> AlReleer { get; set; }
        [Parameter] public Func<string, string?>? AvisoDeOtraFicha { get; set; }
        [Inject] private IMediator Mediator { get; set; } = default!;
        [Inject] private ToastService Toasts { get; set; } = default!;

        private Dictionary<Guid, ActividadCatalogoDto> _catalogo = [];
        private bool _catalogoSolicitado;
        private bool _leyendo;
        private bool _falloCatalogo;
        private bool _guardando;
        private bool _conflicto;
        private Accion? _accion;
        private ActividadContratoDto? _seleccion;
        private string _nombreSeleccion = string.Empty;
        private string _actividad = string.Empty;
        private string _motivo = string.Empty;
        private DateOnly? _fecha;
        private DateOnly? _fechaInicial;
        private bool _fechaNoValida;
        private string? _error;

        internal bool DialogoAbierto => _accion is not null;
        private static DateOnly Hoy => DiaDeNegocio.Hoy();
        private bool Editable => PuedeEscribir && Contrato.EstaAbierto && Contrato.Actividades is not null
            && !(Contrato.FechaFin < Hoy) && !_leyendo && !_falloCatalogo;
        private DateOnly Minimo
        {
            get
            {
                var inicio = _seleccion?.PrimerDia ?? Contrato.FechaInicio;
                return inicio > Hoy ? inicio : Hoy;
            }
        }

        protected override Task OnParametersSetAsync() => _catalogoSolicitado ? Task.CompletedTask : LeerCatalogoAsync();

        private Task ReintentarAsync() => Contrato.Actividades is null ? AlReleer.InvokeAsync(Contrato.Id) : LeerCatalogoAsync();

        private async Task LeerCatalogoAsync()
        {
            if (_leyendo || Contrato.Actividades is null) return;
            _catalogoSolicitado = true;
            _leyendo = true;
            try
            {
                var catalogo = await Mediator.Send(new ObtenerCatalogoBaseQuery());
                var repetidos = catalogo.Actividades.GroupBy(a => a.Nombre, StringComparer.CurrentCultureIgnoreCase)
                    .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
                _catalogo = catalogo.Actividades.ToDictionary(a => a.Id, a => repetidos.Contains(a.Nombre)
                    ? a with { Nombre = $"{a.Nombre} ({a.Codigo})" } : a);
                _falloCatalogo = false;
            }
            catch (Exception)
            {
                _falloCatalogo = true;
            }
            finally
            {
                _leyendo = false;
            }
        }

        // Las dos pestañas pueden leer colecciones distintas y varias Actividades pueden empezar el mismo día.
        private string Nombre(ActividadContratoDto fila) =>
            _catalogo.TryGetValue(fila.ActividadId, out var actividad) ? actividad.Nombre : Textos["FueraCatalogo", fila.ActividadId];

        private DateOnly? UltimoDia(ActividadContratoDto fila)
        {
            if (fila.Anulada) return null;
            var fin = Contrato.FechaFin;
            if (Contrato.FechaCierreReal is { } cierre && (fin is null || cierre < fin)) fin = cierre;
            return fila.UltimoDia is { } ultimo && (fin is null || ultimo < fin) ? ultimo : fin;
        }

        private string TextoUltimoDia(ActividadContratoDto fila) =>
            UltimoDia(fila) is { } fin && fin >= fila.PrimerDia ? ContratoAccesoUi.Fecha(fin) : "—";

        private (string, TonoBadge) EstadoDe(ActividadContratoDto fila)
        {
            if (fila.Anulada) return (Textos["Anulada"], TonoBadge.Neutro);
            var ultimoDia = UltimoDia(fila);
            if (ultimoDia < fila.PrimerDia) return (Textos["FueraDeVigencia"], TonoBadge.Neutro);
            if (!Contrato.EstaAbierto || ultimoDia < Hoy) return (Textos["Pasada"], TonoBadge.Neutro);
            if (fila.PrimerDia > Hoy) return (Textos["Prevista"], TonoBadge.Info);
            return (Textos["Vigente"], TonoBadge.Exito);
        }

        private static bool Abierta(ActividadContratoDto fila) => !fila.Anulada && fila.UltimoDia is null;

        private bool SePuedeRetirar(ActividadContratoDto fila) => Abierta(fila) && !(fila.PrimerDia > Contrato.FechaFin);

        private static bool SePuedeAnular(ActividadContratoDto fila) => Abierta(fila) && fila.PrimerDia > Hoy;

        private string TextoAccion => _accion switch
        {
            Accion.Anadir => Textos["Anadir"],
            Accion.Retirar => Textos["Retirar"],
            _ => Textos["Anular"],
        };

        private string Mensaje => _seleccion is { } fila
            ? Textos[_accion == Accion.Retirar ? "MensajeRetirar" : "MensajeAnular", _nombreSeleccion, ContratoAccesoUi.Fecha(fila.PrimerDia)]
            : Textos["MensajeAnadir"];

        private void Abrir(Accion accion, ActividadContratoDto? fila = null, string nombre = "")
        {
            if (!Editable || DialogoCabeceraAbierto || DialogoAbierto || _guardando) return;
            _accion = accion;
            _seleccion = fila;
            _nombreSeleccion = nombre;
            _actividad = _motivo = string.Empty;
            _fechaInicial = _fecha = accion == Accion.Anular ? null : Minimo;
            _conflicto = _fechaNoValida = false;
            _error = null;
        }

        private bool HayCambios() => _fechaNoValida || _fecha != _fechaInicial || _motivo.Length > 0 || _actividad.Length > 0;

        private async Task CerrarAsync(bool visible)
        {
            if (visible || _guardando || !DialogoAbierto) return;
            _accion = null;
            if (_conflicto) await AlReleer.InvokeAsync(Contrato.Id);
        }

        private async Task ConfirmarAsync()
        {
            if (_guardando || _conflicto || !Editable || _accion is not { } accion) return;
            var actividadId = Guid.Empty;
            if (accion == Accion.Anadir && (!Guid.TryParse(_actividad, out actividadId) || !_catalogo.ContainsKey(actividadId)))
            {
                _error = Textos["Elegir"];
                return;
            }
            if (accion != Accion.Anular && (_fechaNoValida || _fecha is null || _fecha < Minimo || _fecha > Contrato.FechaFin))
            {
                _error = Textos[accion == Accion.Anadir ? "InicioInvalido" : "FinInvalido", ContratoAccesoUi.Fecha(Minimo)];
                return;
            }
            if (accion != Accion.Anadir && (string.IsNullOrWhiteSpace(_motivo) || _motivo.Length > ActividadContrato.LongitudMaximaMotivoCierre))
            {
                _error = Textos["MotivoInvalido", ActividadContrato.LongitudMaximaMotivoCierre];
                return;
            }

            _guardando = true;
            try
            {
                Result resultado = accion == Accion.Anadir
                    ? await Mediator.Send(new AnadirActividadContratoCommand(Contrato.Id, actividadId, _fecha))
                    : await Mediator.Send(new QuitarActividadContratoCommand(_seleccion!.Id, _fecha, _motivo.Trim(), _seleccion.Version));
                if (resultado.EsFallido)
                {
                    _conflicto = resultado.Error.Codigo == ConcurrenciaOptimista.CodigoConflicto;
                    MostrarError(resultado.Error.Codigo switch
                    {
                        ConcurrenciaOptimista.CodigoConflicto when _accion is null => Textos["ConflictoSinDialogo"],
                        ConcurrenciaOptimista.CodigoConflicto => Textos["Conflicto"],
                        "ActividadContrato.Solapada" => Textos["Solapada"],
                        "ActividadContrato.Invalida" => Textos["Invalida"],
                        "ActividadContrato.ActividadNoEncontrada" => Textos["NoDisponible"],
                        _ => Comunes["ErrorAccion"],
                    });
                    return;
                }
                _accion = null;
                Avisar(Textos["Guardado"], TonoToast.Exito);
                await AlActualizar.InvokeAsync(Contrato.Id);
            }
            catch (ConfirmacionDeComandoInciertaException)
            {
                // No se sabe si se guardó: se cierra el diálogo y se relee la ficha.
                _accion = null;
                Avisar(Textos["SinConfirmar"], TonoToast.Advertencia);
                await AlActualizar.InvokeAsync(Contrato.Id);
            }
            catch (Exception)
            {
                MostrarError(Comunes["ErrorAccion"]);
            }
            finally
            {
                _guardando = false;
            }
        }

        private void MostrarError(string mensaje)
        {
            if (_accion is null) Avisar(mensaje, TonoToast.Error);
            else _error = mensaje;
        }

        private void Avisar(string mensaje, TonoToast tono) =>
            Toasts.Mostrar(AvisoDeOtraFicha?.Invoke(mensaje) ?? mensaje, tono);

        public void Dispose()
        {
            _accion = null;
            GC.SuppressFinalize(this);
        }
    }
}
