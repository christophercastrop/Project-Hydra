using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Components;

/// <summary>
/// Las asignaciones de Trabajadores del Tenant TEC a un contrato de acceso, para que el Gestor CAE del Tenant TCE las confirme
/// o las rechace (maqueta «El Gestor CAE confirma o rechaza la asignación», tableros 1 a 3; DECISION_LOG 2026-12-11). Lee
/// <see cref="ObtenerAsignacionesContratoAccesoQuery"/> y escribe solo con <see cref="DecidirAsignacionTrabajadorCommand"/>, una
/// asignación por envío: la autoridad (capacidad GestionarInbound, lado de gestión, sin Sesión Privilegiada ni impersonación,
/// Asignación de Cartera) y el cupo los decide cada envío del Command y su función. La pantalla no asigna: asigna solo el
/// Administrador de la Empresa contratista (n.º 11 del 2026-12-05).
///
/// <para>
/// <b>Reglas de la entrada del 2026-12-11.</b> El rechazo no lleva motivo. Confirmar no pide diálogo salvo al superar el máximo
/// del contrato; rechazar sí, porque una rechazada no se vuelve a confirmar. Una confirmada se rechaza desde el menú de su fila.
/// Confirmar en bloque solo confirma: envía un <see cref="DecidirAsignacionTrabajadorCommand"/> por asignación, sin superar nunca
/// el máximo (<c>SuperarCupo</c> siempre falso); las que no caben quedan pendientes y cada decisión es independiente.
/// </para>
///
/// <para>
/// <b>Qué decide la pantalla y qué no.</b> El recuento de confirmadas que enseña y con el que anticipa si se supera el máximo
/// sale de la lista leída; quien cuenta de verdad es la función. Si la función responde que se supera el máximo aunque la
/// lista dijera que cabía, se abre el diálogo de superarlo. Si un envío responde que el actor no puede decidir (sin capacidad
/// o en nombre de otro), la pantalla pasa a solo lectura: las acciones quedan deshabilitadas con el motivo escrito.
/// </para>
///
/// <para>
/// <b>Huecos declarados.</b> Sin la lectura (quien no tiene el permiso de gestión, o una lectura que no ve el contrato) el panel
/// no se pinta: la Query responde <c>null</c> sin decir el motivo. La Query da una lista vacía, sin decir por qué, cuando el
/// contrato no pasa su comprobación previa (C1 a C3; por ejemplo, antes de su <c>FechaInicio</c>): el panel enseña entonces el
/// estado vacío de la maqueta («aún no ha asignado Trabajadores») aunque haya asignaciones por decidir, que no se pueden decidir
/// desde aquí hasta que el contrato empiece.
/// </para>
///
/// <para>
/// <b>Traza (DN-c).</b> Cada lectura de la lista deja su traza confirmada en el Tenant TEC antes de entregar datos (la escriben
/// las funciones de la base, <c>AnadeLecturaAsignacionesConTestigo</c>). Por eso la pantalla lee una vez al abrir y una vez
/// tras cada decisión o bloque, nunca dentro de una transacción ni por cada fila.
/// </para>
/// </summary>
public partial class PanelAsignacionesContrato
{
    private enum Dialogo
    {
        Ninguno,
        SuperarMaximo,
        Rechazar,
        Bloque,
    }

    private const string FiltroPendiente = nameof(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);
    private const string FiltroConfirmada = nameof(EstadoAsignacionTrabajadorContrato.Confirmada);
    private const string FiltroRechazada = nameof(EstadoAsignacionTrabajadorContrato.Rechazada);

    [Parameter] public Guid ContratoId { get; set; }

    /// <summary>La razón social de la Empresa contratista del contrato, para los textos que la nombran.</summary>
    [Parameter] public string? Empresa { get; set; }

    /// <summary>El nombre del Centro del contrato, que es como la maqueta nombra el contrato en el diálogo de superar el máximo.</summary>
    [Parameter] public string? Contrato { get; set; }

    /// <summary>El máximo de Trabajadores del contrato (<c>CupoTrabajadores</c>); sin él no hay máximo que superar.</summary>
    [Parameter] public int? Cupo { get; set; }

    /// <summary>Tras cada decisión que cambió algo: la ficha vuelve a leer lo que depende de las asignaciones (las credenciales).</summary>
    [Parameter] public EventCallback OnDecidido { get; set; }

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private IStringLocalizer<TextosContratosAcceso> Textos { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;

    private IReadOnlyList<AsignacionContratoAccesoDto>? _asignaciones;
    private bool _cargando = true;
    private bool _errorCarga;
    private bool _sinLectura;
    private DateTime _leidoEnUtc;
    private Guid _contratoCargado;

    private bool _soloLectura;
    private string? _filtro;
    private readonly HashSet<Guid> _seleccion = [];

    private Dialogo _dialogo = Dialogo.Ninguno;
    private AsignacionContratoAccesoDto? _sujeto;
    private IReadOnlyList<AsignacionContratoAccesoDto> _bloque = [];
    private bool _enProgreso;
    private string? _error;

    private string NombreEmpresa => string.IsNullOrWhiteSpace(Empresa) ? Textos["EmpresaNoDisponible"].Value : Empresa;

    private string NombreContrato => string.IsNullOrWhiteSpace(Contrato) ? Textos["CentroNoDisponible"].Value : Contrato;

    private IReadOnlyList<AsignacionContratoAccesoDto> Todas => _asignaciones ?? [];

    private int Confirmadas => Todas.Count(a => a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada);

    private int PorDecidir => Todas.Count(a => a.Estado == EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);

    private int Rechazadas => Todas.Count(a => a.Estado == EstadoAsignacionTrabajadorContrato.Rechazada);

    private bool PuedeDecidir => !_soloLectura;

    private IReadOnlyList<AsignacionContratoAccesoDto> Visibles => _filtro is null
        ? Todas
        : Todas.Where(a => _filtro.Split(SeleccionEstados.Separador).Contains(a.Estado.ToString())).ToList();

    private IReadOnlyList<OpcionFranjaEstado> OpcionesFiltro =>
    [
        new(Textos["AsigFiltroPorDecidir"], TonoBadge.Advertencia, FiltroPendiente),
        new(Textos["AsigFiltroConfirmadas"], TonoBadge.Exito, FiltroConfirmada),
        new(Textos["AsigFiltroRechazadas"], TonoBadge.Peligro, FiltroRechazada),
    ];

    private IReadOnlyDictionary<string, int> Recuentos => new Dictionary<string, int>
    {
        [FiltroPendiente] = PorDecidir,
        [FiltroConfirmada] = Confirmadas,
        [FiltroRechazada] = Rechazadas,
    };

    /// <summary>Las seleccionadas que siguen por decidir en la última lectura, en el orden de la lista.</summary>
    private IReadOnlyList<AsignacionContratoAccesoDto> Seleccionadas => Todas
        .Where(a => a.Estado == EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar && _seleccion.Contains(a.AsignacionId))
        .ToList();

    private IReadOnlyList<AsignacionContratoAccesoDto> PendientesVisibles => Visibles
        .Where(a => a.Estado == EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar)
        .ToList();

    private bool TodasVisiblesSeleccionadas => PendientesVisibles.Count > 0 && PendientesVisibles.All(a => _seleccion.Contains(a.AsignacionId));

    private string HoraLectura => _leidoEnUtc.EnHoraPeninsular().ToString("HH:mm");

    /// <summary>Cuántas de <paramref name="cantidad"/> caben en el máximo según la lista leída; sin máximo, todas.</summary>
    private int CabenDe(int cantidad) => Cupo is { } cupo ? Math.Clamp(cupo - Confirmadas, 0, cantidad) : cantidad;

    private bool SuperaElMaximoConUnaMas => Cupo is { } cupo && Confirmadas + 1 > cupo;

    protected override async Task OnParametersSetAsync()
    {
        if (_contratoCargado != ContratoId)
        {
            _contratoCargado = ContratoId;
            _seleccion.Clear();
            _soloLectura = false;
            await CargarAsync();
        }
    }

    private async Task CargarAsync()
    {
        _cargando = true;
        _errorCarga = false;
        await LeerAsync();
        _cargando = false;
    }

    private async Task LeerAsync()
    {
        try
        {
            _asignaciones = await Mediator.Send(new ObtenerAsignacionesContratoAccesoQuery(ContratoId));
            _sinLectura = _asignaciones is null;
            _leidoEnUtc = DateTime.UtcNow;
        }
        catch (Exception)
        {
            _asignaciones = null;
            _errorCarga = true;
        }

        // La selección solo guarda las que siguen por decidir: una decidida o retirada mientras tanto se suelta.
        _seleccion.IntersectWith(Todas
            .Where(a => a.Estado == EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar)
            .Select(a => a.AsignacionId));
    }

    internal static string ClaveEstado(EstadoAsignacionTrabajadorContrato estado) => estado switch
    {
        EstadoAsignacionTrabajadorContrato.Confirmada => "AsigEstadoConfirmada",
        EstadoAsignacionTrabajadorContrato.Rechazada => "AsigEstadoRechazada",
        _ => "AsigEstadoPendiente",
    };

    internal static TonoBadge TonoEstado(EstadoAsignacionTrabajadorContrato estado) => estado switch
    {
        EstadoAsignacionTrabajadorContrato.Confirmada => TonoBadge.Exito,
        EstadoAsignacionTrabajadorContrato.Rechazada => TonoBadge.Peligro,
        _ => TonoBadge.Advertencia,
    };

    private static string NombreDe(AsignacionContratoAccesoDto a) => $"{a.Nombre} {a.Apellidos}".Trim();

    private static string Fecha(DateTime utc) => ContratoAccesoUi.Fecha(DiaDeNegocio.De(utc));

    /// <summary>El DNI solo de una Confirmada, y enmascarado como en portería; la lectura ya lo da null en otro estado (D7).</summary>
    private string TextoDocumento(AsignacionContratoAccesoDto a) => a switch
    {
        { Estado: EstadoAsignacionTrabajadorContrato.Confirmada, Dni: { Length: > 0 } dni } => Textos["AsigDni", DniParcialAptosHoy.Enmascarar(dni)],
        { Estado: EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar } => Textos["AsigDocumentoAlConfirmar"],
        { Estado: EstadoAsignacionTrabajadorContrato.Rechazada } => Textos["AsigDocumentoNoSeMuestra"],
        _ => Textos["SinDato"],
    };

    private string? TextoDecidida(AsignacionContratoAccesoDto a) => a switch
    {
        { Estado: EstadoAsignacionTrabajadorContrato.Confirmada, DecididaEnUtc: { } d } => Textos["AsigConfirmadaEl", Fecha(d)].Value,
        { Estado: EstadoAsignacionTrabajadorContrato.Rechazada, DecididaEnUtc: { } d } => Textos["AsigRechazadaEl", Fecha(d)].Value,
        _ => null,
    };

    private static string Singular(int n, string una, string varias) => n == 1 ? una : varias;

    /// <summary>En el diálogo del bloque entran, por orden, las primeras <paramref name="caben"/> asignaciones.</summary>
    private static bool EntraEnElBloque(int posicion, int caben) => posicion < caben;

    private string TextoError(Error error) => error.Codigo switch
    {
        var c when c == DecisionAsignacionTrabajadorErrores.Retirada.Codigo => $"{Textos["AsigErrRetiradaTitulo"]} {Textos["AsigErrRetiradaTexto"]}",
        var c when c == DecisionAsignacionTrabajadorErrores.YaRechazada.Codigo => $"{Textos["AsigErrYaRechazadaTitulo"]} {Textos["AsigErrYaRechazadaTexto"]}",
        var c when c == DecisionAsignacionTrabajadorErrores.NoEncontrada.Codigo => $"{Textos["AsigErrNoEncontradaTitulo"]} {Textos["AsigErrNoEncontradaTexto"]}",
        // La puerta de línea Inbound del pipeline: su propio mensaje, como hace la ficha con los Commands del contrato, y no
        // un «inténtalo de nuevo» que invita a reintentar sin fin.
        var c when c == ErroresPuertaLineaInbound.SinLineaInbound.Codigo => error.Mensaje,
        _ => $"{Textos["AsigErrGenericoTitulo"]} {Textos["AsigErrGenericoTexto"]}",
    };

    /// <summary>
    /// La negativa de autoridad: sin capacidad (o lado de gestión, o la negativa de la base, que el handler responde igual) y en
    /// nombre de otro o con Sesión Privilegiada (D3).
    /// </summary>
    private static bool EsNegativaDeAutoridad(Error error) =>
        error.Codigo == AutorizacionInboundErrores.SinCapacidad.Codigo
        || error.Codigo == DecisionAsignacionTrabajadorErrores.SinActuarEnNombreDeOtro.Codigo;

    /// <summary>Lo que corta un bloque: las siguientes asignaciones tendrían la misma respuesta.</summary>
    private static bool CortaElBloque(Error error) =>
        EsNegativaDeAutoridad(error) || error.Codigo == ErroresPuertaLineaInbound.SinLineaInbound.Codigo;

    /// <summary>Al filtrar, la selección se queda solo con lo que se ve: la barra nunca confirma filas ocultas.</summary>
    private void CambiarFiltro(string? valor)
    {
        _filtro = string.IsNullOrEmpty(valor) ? null : valor;
        _seleccion.IntersectWith(PendientesVisibles.Select(a => a.AsignacionId));
    }

    private void AlternarSeleccion(Guid id, bool marcada)
    {
        if (marcada)
            _seleccion.Add(id);
        else
            _seleccion.Remove(id);
    }

    private void AlternarSeleccionVisibles(bool marcadas)
    {
        foreach (var a in PendientesVisibles)
            AlternarSeleccion(a.AsignacionId, marcadas);
    }

    private void QuitarSeleccion() => _seleccion.Clear();

    private void CerrarDialogo(bool visible)
    {
        if (!visible && !_enProgreso)
            _dialogo = Dialogo.Ninguno;
    }

    private void AbrirRechazar(AsignacionContratoAccesoDto a)
    {
        if (_enProgreso || !PuedeDecidir)
            return;

        _sujeto = a;
        _error = null;
        _dialogo = Dialogo.Rechazar;
    }

    /// <summary>
    /// «Confirmar asignación» de la fila: sin diálogo, salvo que la lista ya diga que se supera el máximo (n.º 3). Si la lista
    /// decía que cabía y la función responde que no, se abre el mismo diálogo.
    /// </summary>
    private async Task ConfirmarAsync(AsignacionContratoAccesoDto a)
    {
        if (_enProgreso || !PuedeDecidir)
            return;

        _sujeto = a;
        _error = null;
        if (SuperaElMaximoConUnaMas)
        {
            _dialogo = Dialogo.SuperarMaximo;
            return;
        }

        await EjecutarAsync(() => DecidirUnaAsync(a, DecisionAsignacionTrabajador.Confirmar, superarCupo: false));
    }

    private Task ConfirmarSuperandoAsync() =>
        _sujeto is { } a ? EjecutarAsync(() => DecidirUnaAsync(a, DecisionAsignacionTrabajador.Confirmar, superarCupo: true)) : Task.CompletedTask;

    private Task RechazarAsync() =>
        _sujeto is { } a ? EjecutarAsync(() => DecidirUnaAsync(a, DecisionAsignacionTrabajador.Rechazar, superarCupo: false)) : Task.CompletedTask;

    private async Task DecidirUnaAsync(AsignacionContratoAccesoDto a, DecisionAsignacionTrabajador decision, bool superarCupo)
    {
        var resultado = await Mediator.Send(new DecidirAsignacionTrabajadorCommand(ContratoId, a.AsignacionId, decision, superarCupo));
        if (!resultado.EsExitoso)
        {
            if (resultado.Error.Codigo == DecisionAsignacionTrabajadorErrores.SuperaCupo.Codigo && !superarCupo)
            {
                // La lista decía que cabía; quien cuenta es la función. Se relee para que el diálogo enseñe las cifras de ahora; sin
                // una lectura buena el diálogo diría cifras que no son («0 de 20»), así que no se abre y se pide reintentar.
                await LeerAsync();
                if (_asignaciones is null)
                {
                    _dialogo = Dialogo.Ninguno;
                    _error = $"{Textos["AsigErrGenericoTitulo"]} {Textos["AsigErrGenericoTexto"]}";
                    return;
                }

                _dialogo = Dialogo.SuperarMaximo;
                return;
            }

            if (EsNegativaDeAutoridad(resultado.Error))
            {
                _soloLectura = true;
                _dialogo = Dialogo.Ninguno;
                return;
            }

            _error = TextoError(resultado.Error);
            await LeerAsync();
            return;
        }

        _dialogo = Dialogo.Ninguno;
        var nombre = NombreDe(a);
        var mensaje = (resultado.Valor, decision) switch
        {
            (ResultadoDecisionAsignacionTrabajador.Confirmada, _) => Textos["AsigToastConfirmada", nombre].Value,
            (ResultadoDecisionAsignacionTrabajador.Rechazada, _) => Textos["AsigToastRechazada", nombre].Value,
            (_, DecisionAsignacionTrabajador.Confirmar) => Textos["AsigToastSinCambiosConfirmada", nombre].Value,
            _ => Textos["AsigToastSinCambiosRechazada", nombre].Value,
        };
        ToastService.Mostrar(mensaje,
            resultado.Valor == ResultadoDecisionAsignacionTrabajador.SinCambios ? TonoToast.Info : TonoToast.Exito);
        await LeerAsync();
        if (resultado.Valor != ResultadoDecisionAsignacionTrabajador.SinCambios)
            await OnDecidido.InvokeAsync();
    }

    /// <summary>
    /// «Confirmar N asignaciones» de la barra de selección: sin diálogo si caben todas según la lista; si no caben, el diálogo
    /// dice cuáles se confirman y cuáles quedan pendientes (n.º 2 y 3).
    /// </summary>
    private async Task ConfirmarSeleccionAsync()
    {
        if (_enProgreso || !PuedeDecidir)
            return;

        _bloque = Seleccionadas;
        _error = null;
        if (_bloque.Count == 0)
            return;

        if (CabenDe(_bloque.Count) < _bloque.Count)
        {
            _dialogo = Dialogo.Bloque;
            return;
        }

        await EjecutarAsync(ConfirmarBloqueAsync);
    }

    /// <summary>
    /// Desde el diálogo de «no caben todas» solo se envían las que el diálogo dijo que se confirman: las demás quedan pendientes
    /// sin tocarlas, aunque la función tuviera sitio para alguna más.
    /// </summary>
    private Task ConfirmarBloqueDesdeDialogoAsync()
    {
        _bloque = _bloque.Take(CabenDe(_bloque.Count)).ToList();
        return _bloque.Count == 0 ? Task.CompletedTask : EjecutarAsync(ConfirmarBloqueAsync);
    }

    /// <summary>
    /// Una decisión por asignación, en el orden de la lista y sin superar nunca el máximo: la función rechaza la que ya no cabe
    /// y esa queda pendiente. Una negativa de autoridad o de línea corta el bloque, porque las siguientes tendrían la misma
    /// respuesta. Un fallo inesperado en una asignación no oculta las ya confirmadas: se anota y se sigue, y al final siempre se
    /// relee y se avisa de lo que de verdad cambió.
    /// </summary>
    private async Task ConfirmarBloqueAsync()
    {
        var bloque = _bloque;
        var confirmadas = 0;
        var notas = new List<string>();
        Error? corte = null;
        foreach (var a in bloque)
        {
            var nombre = NombreDe(a);
            Result<ResultadoDecisionAsignacionTrabajador> resultado;
            try
            {
                resultado = await Mediator.Send(
                    new DecidirAsignacionTrabajadorCommand(ContratoId, a.AsignacionId, DecisionAsignacionTrabajador.Confirmar, SuperarCupo: false));
            }
            catch (Exception)
            {
                notas.Add(Textos["AsigToastLoteNoConfirmada", nombre].Value);
                continue;
            }

            if (resultado.EsExitoso)
            {
                // Ya Confirmada por otra persona: no se cuenta como confirmada ahora.
                if (resultado.Valor == ResultadoDecisionAsignacionTrabajador.SinCambios)
                    notas.Add(Textos["AsigToastSinCambiosConfirmada", nombre].Value);
                else
                    confirmadas++;
                continue;
            }

            if (CortaElBloque(resultado.Error))
            {
                corte = resultado.Error;
                break;
            }

            notas.Add(resultado.Error.Codigo switch
            {
                var c when c == DecisionAsignacionTrabajadorErrores.Retirada.Codigo => Textos["AsigToastLoteRetirada", nombre].Value,
                var c when c == DecisionAsignacionTrabajadorErrores.SuperaCupo.Codigo => Textos["AsigToastLotePendiente", nombre].Value,
                _ => Textos["AsigToastLoteNoConfirmada", nombre].Value,
            });
        }

        _dialogo = Dialogo.Ninguno;
        _seleccion.Clear();
        if (corte is { } negativa)
        {
            if (EsNegativaDeAutoridad(negativa))
                _soloLectura = true;
            else
                _error = TextoError(negativa);
        }

        await LeerAsync();
        if (confirmadas > 0)
            await OnDecidido.InvokeAsync();

        if (corte is not null && confirmadas == 0)
            return;

        if (confirmadas == bloque.Count && bloque.Count == 1)
        {
            ToastService.Mostrar(Textos["AsigToastConfirmada", NombreDe(bloque[0])], TonoToast.Exito);
        }
        else if (confirmadas == bloque.Count)
        {
            ToastService.Mostrar(Cupo is { } cupo
                ? Textos["AsigToastLote", confirmadas, Confirmadas, cupo]
                : Textos["AsigToastLoteSinMaximo", confirmadas], TonoToast.Exito);
        }
        else
        {
            var texto = string.Join(" ", new[] { Textos["AsigToastLoteParcial", confirmadas, bloque.Count].Value }.Concat(notas));
            ToastService.Mostrar(texto, TonoToast.Info);
        }
    }

    private async Task EjecutarAsync(Func<Task> accion)
    {
        _enProgreso = true;
        _error = null;
        try
        {
            await accion();
        }
        catch (Exception)
        {
            _error = $"{Textos["AsigErrGenericoTitulo"]} {Textos["AsigErrGenericoTexto"]}";
        }
        finally
        {
            _enProgreso = false;
        }
    }
}
