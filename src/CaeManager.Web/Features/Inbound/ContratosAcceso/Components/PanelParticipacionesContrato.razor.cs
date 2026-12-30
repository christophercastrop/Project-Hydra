using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnadirParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnularParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RetirarParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEmpresasContratistas;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Services;
using MediatR;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos
{
    public sealed class TextosParticipacionesContrato;
}

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Components
{
    public partial class PanelParticipacionesContrato : IDisposable
    {
        private enum Accion { Anadir, Retirar, Anular }

        [Parameter, EditorRequired] public ContratoAccesoDto Contrato { get; set; } = default!;
        [Parameter] public SerieDeLecturas? Serie { get; set; }
        [Parameter] public IReadOnlyDictionary<Guid, string>? NombresPorParticipacion { get; set; }
        [Parameter] public bool PuedeEscribir { get; set; }
        [Parameter] public bool DialogoCabeceraAbierto { get; set; }
        [Parameter] public EventCallback<Guid> AlActualizar { get; set; }
        [Parameter] public Func<string, string?>? AvisoDeOtraFicha { get; set; }

        [Inject] private IMediator Mediator { get; set; } = default!;
        [Inject] private ToastService Toasts { get; set; } = default!;

        private readonly Dictionary<Guid, int> _numeros = [];
        private IReadOnlyList<ParticipacionContratoAccesoDto> _primerasActivas = [];
        private IReadOnlyList<EmpresaContratistaOpcionDto> _opciones = [];
        private Accion? _accion;
        private ParticipacionContratoAccesoDto? _seleccion;
        private EfectoRetiradaParticipacionDto? _efecto;
        private Task? _calculo;
        private bool _calculando;
        private CancellationTokenSource? _cancelarCalculo;
        private ContratoAccesoDto? _leido;
        private (string Empresa, DateOnly? Fecha) _inicial;
        private string _empresa = string.Empty;
        private TratamientoRequisitosReingreso? _tratamiento;
        private DateOnly? _fecha;
        private bool _fechaNoValida;
        private bool _ocupado;
        private string? _aviso;
        private string? _error;

        internal bool DialogoAbierto => _accion is not null;
        private bool Editable => PuedeEscribir && Contrato.EstaAbierto && Contrato.ParticipacionesCargadas;
        private bool PuedeAbrir => Editable && !_ocupado && !DialogoAbierto && !DialogoCabeceraAbierto;
        private IEnumerable<ParticipacionContratoAccesoDto> Activas =>
            Contrato.Participaciones.Where(p => p.Estado == EstadoParticipacionContrato.Activa);

        protected override void OnParametersSet()
        {
            // Un repintado de la ficha no cierra el diálogo; una lectura nueva del contrato parte de cero.
            if (ReferenceEquals(_leido, Contrato)) return;
            _leido = Contrato;
            _cancelarCalculo?.Cancel();
            _accion = null;
            _seleccion = null;
            _aviso = null;
            _numeros.Clear();

            // La excepción A-2 del selector de alta nunca sirve para completar nombres en la ficha.
            foreach (var fila in Contrato.Participaciones)
                _numeros[fila.Id] = _numeros.Count + 1;

            // Para cada fila basta la primera alta activa distinta de la suya.
            _primerasActivas = Activas.OrderBy(p => p.FechaAlta).Take(2).ToArray();
        }

        private string Nombre(ParticipacionContratoAccesoDto fila) =>
            NombresPorParticipacion is not null && NombresPorParticipacion.TryGetValue(fila.Id, out var nombre)
                ? nombre
                : Textos["SinNombre", _numeros[fila.Id]];

        private (string, TonoBadge) EstadoDe(ParticipacionContratoAccesoDto fila) => fila.Estado switch
        {
            EstadoParticipacionContrato.Anulada => (Textos["Anulada"], TonoBadge.Neutro),
            EstadoParticipacionContrato.Retirada => (Textos["Retirada"], TonoBadge.Neutro),
            _ when fila.FechaAlta > DiaDeNegocio.Hoy() => (Textos["Futura"], TonoBadge.Info),
            _ => (Textos["Activa"], TonoBadge.Exito),
        };

        // La retirada es efectiva ese mismo día. Una futura solo cuenta como relevo para la anulación.
        private DateOnly? PrimerRelevo(ParticipacionContratoAccesoDto fila) =>
            _primerasActivas.FirstOrDefault(p => p.Id != fila.Id)?.FechaAlta;

        private DateOnly UltimaRetiradaPosible => Contrato.FechaFin is { } fin && fin < DiaDeNegocio.Hoy() ? fin : DiaDeNegocio.Hoy();

        private Accion? Salida(ParticipacionContratoAccesoDto fila)
        {
            if (fila.Estado != EstadoParticipacionContrato.Activa || PrimerRelevo(fila) is not { } relevo)
                return null;
            if (fila.FechaAlta > DiaDeNegocio.Hoy()) return Accion.Anular;
            return relevo <= UltimaRetiradaPosible && fila.FechaAlta <= UltimaRetiradaPosible ? Accion.Retirar : null;
        }

        private DateOnly Minimo
        {
            get
            {
                if (_seleccion is { } fila)
                    return PrimerRelevo(fila) is { } relevo && relevo > fila.FechaAlta ? relevo : fila.FechaAlta;

                if (Guid.TryParse(_empresa, out var id) && UltimaRetirada(id) is { } retirada)
                    return retirada.AddDays(1);
                return Contrato.FechaInicio;
            }
        }

        private bool EsReingreso => Guid.TryParse(_empresa, out var id)
            && Contrato.Participaciones.Any(p => p.EmpresaContratistaId == id && p.Estado != EstadoParticipacionContrato.Activa);

        private DateOnly? UltimaRetirada(Guid empresaId) => Contrato.Participaciones
            .Where(p => p.EmpresaContratistaId == empresaId && p.Estado == EstadoParticipacionContrato.Retirada)
            .Max(p => p.FechaRetirada);

        private DateOnly? Maximo => _accion == Accion.Retirar ? UltimaRetiradaPosible : Contrato.FechaFin;

        private string TextoAccion(Accion accion) => accion switch
        {
            Accion.Anadir => Textos["Anadir"],
            Accion.Retirar => Textos["Retirar"],
            _ => Textos["Anular"],
        };

        private string Mensaje => _seleccion is { } fila
            ? Textos[_accion == Accion.Retirar ? "MensajeRetirar" : "MensajeAnular", Nombre(fila), ContratoAccesoUi.Fecha(fila.FechaAlta)]
            : Textos["MensajeAnadir"];

        private string TextoEfecto => _efecto switch
        {
            _ when _calculando => Textos["EfectoRetirarCalculando"],
            null => Textos["EfectoRetirarSinDato"],
            { SinAcceso: 0 } => Textos["EfectoRetirarNinguno"],
            { } efecto => Textos["EfectoRetirar", efecto.SinAcceso, efecto.Dentro],
        };

        // El recuento informa y no retrasa la retirada: el diálogo se abre ya y el recuento llega después.
        private async Task AbrirSalidaAsync(Accion accion, ParticipacionContratoAccesoDto fila)
        {
            if (!PuedeAbrir) return;
            var leido = Contrato;
            await DetenerCalculoAsync();
            // Otra pulsación o una relectura pudieron adelantarse durante la espera.
            if (!PuedeAbrir || !ReferenceEquals(leido, _leido)) return;
            Abrir(accion, fila);
            if (accion != Accion.Retirar) return;
            _efecto = null;
            _calculando = true;
            var cancelacion = new CancellationTokenSource();
            _cancelarCalculo = cancelacion;
            _calculo = CalcularEfectoAsync(leido, fila.Id, cancelacion);
        }

        private async Task CalcularEfectoAsync(ContratoAccesoDto leido, Guid participacionId, CancellationTokenSource cancelacion)
        {
            var cancellationToken = cancelacion.Token;
            try
            {
                using var turno = await SerieDeLecturas.TomarSiHayAsync(Serie, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                var ficha = await Mediator.Send(
                    new ObtenerContratoAccesoPorIdQuery(leido.Id) { ParticipacionARetirar = participacionId }, cancellationToken);
                if (!cancellationToken.IsCancellationRequested && ficha is not null && ficha.Version == leido.Version)
                    _efecto = ficha.EfectoRetirada;
            }
            catch (Exception)
            {
                // Sin recuento: el diálogo dice que no se ha podido calcular.
            }
            finally
            {
                _cancelarCalculo = null;
                cancelacion.Dispose();
                _calculando = false;
            }
            if (!cancellationToken.IsCancellationRequested) StateHasChanged();
        }

        // El DbContext del circuito no admite dos operaciones a la vez: lo que siga espera a que el recuento haya salido.
        private async Task DetenerCalculoAsync()
        {
            _cancelarCalculo?.Cancel();
            if (_calculo is { } calculo) await calculo;
        }

        private async Task AbrirAltaAsync()
        {
            if (!PuedeAbrir) return;
            var leido = Contrato;
            _ocupado = true;
            _aviso = null;
            try
            {
                await DetenerCalculoAsync();
                if (!ReferenceEquals(leido, _leido) || DialogoCabeceraAbierto) return;
                using var turno = await SerieDeLecturas.TomarSiHayAsync(Serie, CancellationToken.None);
                if (!ReferenceEquals(leido, _leido) || DialogoCabeceraAbierto) return;
                var empresas = await Mediator.Send(new ObtenerEmpresasContratistasQuery());
                // Durante la consulta se pudo releer la ficha, desmontar el panel o abrir un diálogo de cabecera.
                if (!ReferenceEquals(leido, _leido) || DialogoCabeceraAbierto) return;
                var activas = Activas.Select(p => p.EmpresaContratistaId).ToHashSet();
                _opciones = [.. empresas.Where(e => e.Id != Contrato.ClienteEmpresarialId && !activas.Contains(e.Id))];
                if (_opciones.Count == 0)
                {
                    _aviso = Textos["SinOpciones"];
                    return;
                }
                _empresa = string.Empty;
                _tratamiento = null;
            }
            catch (Exception)
            {
                if (ReferenceEquals(leido, _leido) && !DialogoCabeceraAbierto) _aviso = Comunes["ErrorAccion"];
                return;
            }
            finally
            {
                _ocupado = false;
            }
            Abrir(Accion.Anadir, null);
        }

        private void Abrir(Accion accion, ParticipacionContratoAccesoDto? fila)
        {
            if (!PuedeAbrir) return;
            _accion = accion;
            _seleccion = fila;
            _fecha = accion == Accion.Retirar ? UltimaRetiradaPosible : null;
            _fechaNoValida = false;
            _inicial = (_empresa, _fecha);
            _error = null;
        }

        private bool HayCambios() => _fechaNoValida || (_empresa, _fecha) != _inicial;

        private void Cerrar(bool visible)
        {
            if (visible || _ocupado) return;
            _cancelarCalculo?.Cancel();
            _accion = null;
        }

        private async Task ConfirmarAsync()
        {
            if (_ocupado || !Editable || _accion is not { } accion) return;
            var empresaId = Guid.Empty;
            if (accion == Accion.Anadir && (!Guid.TryParse(_empresa, out empresaId) || !_opciones.Any(e => e.Id == empresaId)))
            {
                _error = Comunes["AltaEmpresaElegir"];
                return;
            }
            if (accion != Accion.Anular && (_fechaNoValida || _fecha is null || _fecha < Minimo || _fecha > Maximo))
            {
                _error = Textos[accion == Accion.Anadir ? "AltaInvalida" : "RetiradaInvalida"];
                return;
            }

            if (accion == Accion.Anadir && EsReingreso && _tratamiento is null)
            {
                _error = Textos["ElegirTratamiento"];
                return;
            }

            var leido = Contrato;
            _ocupado = true;
            try
            {
                await DetenerCalculoAsync();
                if (!ReferenceEquals(leido, _leido) || _accion != accion || !Editable) return;
                Result resultado = accion switch
                {
                    Accion.Anadir => await Mediator.Send(new AnadirParticipacionContratoAccesoCommand(
                        Contrato.Id, empresaId, _fecha!.Value, Contrato.Version, _tratamiento)),
                    Accion.Retirar => await Mediator.Send(new RetirarParticipacionContratoAccesoCommand(Contrato.Id, _seleccion!.Id, _fecha!.Value, Contrato.Version)),
                    _ => await Mediator.Send(new AnularParticipacionContratoAccesoCommand(Contrato.Id, _seleccion!.Id, Contrato.Version)),
                };
                if (resultado.EsFallido && resultado.Error.Codigo != ConcurrenciaOptimista.CodigoConflicto)
                {
                    MostrarError(resultado.Error.Mensaje);
                    return;
                }

                _accion = null;
                if (resultado.EsFallido)
                    Avisar(resultado.Error.Mensaje, TonoToast.Error);
                else
                    Avisar(Textos["Guardado"], TonoToast.Exito);
                await AlActualizar.InvokeAsync(Contrato.Id);
            }
            catch (Exception)
            {
                MostrarError(Comunes["ErrorAccion"]);
            }
            finally
            {
                _ocupado = false;
            }
        }

        // La relectura y el desmontaje cierran el diálogo incluso con un envío pendiente.
        private void MostrarError(string mensaje)
        {
            if (_accion is null) Avisar(mensaje, TonoToast.Error);
            else _error = mensaje;
        }

        private void Avisar(string mensaje, TonoToast tono) =>
            Toasts.Mostrar(AvisoDeOtraFicha?.Invoke(mensaje) ?? mensaje, tono);

        public void Dispose()
        {
            _leido = null;
            _cancelarCalculo?.Cancel();
            _accion = null;
            GC.SuppressFinalize(this);
        }
    }
}
