using CaeManager.Application.Inbound.AccesoFisico.Credenciales;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using CaeManager.Web.Features.Inbound.Validacion;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Components;

/// <summary>
/// Credenciales de los Trabajadores de un contrato de acceso (tableros 3.1, 3.3, 3.4 y 3.5). Emitir es la acción de la fila;
/// regenerar y revocar viven en su menú y solo valen para una credencial Emitida. Un error de «ya emitida» o de cambio
/// simultáneo no pisa nada: se pide actualizar la ficha. Regenerar y revocar mandan la versión que se vio en el diálogo: si
/// otra persona cambió la credencial mientras tanto, el Command responde conflicto sin escribir.
///
/// <para>
/// <b>Lo que la pantalla deja de ofrecer.</b> Emitir, regenerar y revocar comparten la regla: tras cada lectura, si la fila ya no
/// admite la acción del diálogo abierto, el diálogo se cierra; y si la acción había fallado, su error va a un aviso. Si la
/// admite, el diálogo sigue abierto y enseña el error. El aviso de revocación con «Emitir credencial» se retira cuando ya no se
/// puede emitir. Mientras hay una operación en vuelo no se cambia de Trabajador. La decisión de verdad sigue siendo de cada Command.
/// </para>
///
/// <para>
/// <b>Huecos declarados frente a la maqueta.</b> La lectura no da el puesto ni el documento del Trabajador ni los Centros
/// donde valdrá la credencial (la cartera del actor no se amplía para listarlos), ni quién emitió: el diálogo no los enseña.
/// </para>
/// </summary>
public partial class PanelCredencialesContrato : IDisposable
{
    private enum DialogoCredencial
    {
        Ninguno,
        Emitir,
        Emitida,
        Regenerar,
        Revocar,
    }

    private static readonly MotivoRevocacionCredencial[] Motivos =
    [
        MotivoRevocacionCredencial.PerdidaOExtravio,
        MotivoRevocacionCredencial.UsoIndebido,
        MotivoRevocacionCredencial.FinDeLaRelacion,
        MotivoRevocacionCredencial.Otro,
    ];

    /// <summary>
    /// «Fin de la relación» solo se ofrece si la lectura dice que este contrato ha terminado y que ningún otro sostiene el
    /// carné: con cualquier otro estado el Command lo rechazaría.
    /// </summary>
    private IEnumerable<MotivoRevocacionCredencial> MotivosDe(TrabajadorCredencialDto sujeto) =>
        Motivos.Where(m => m != MotivoRevocacionCredencial.FinDeLaRelacion || PermiteFin(sujeto));

    // La fila de la última lectura, no la que se capturó al abrir el diálogo: tras un fallo se relee y puede haber cambiado.
    private bool PermiteFin(TrabajadorCredencialDto sujeto) => FilaDe(sujeto)?.RevisarRevocacionPorFin == true;

    /// <summary>
    /// El motivo de negocio de cada fallo de los Commands, con su texto en el idioma de la pantalla (como en
    /// <c>QuienLeeTenantTecConBackend</c> y <c>AltaTenantTce</c>). Un código que no está aquí cae al mensaje genérico.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> ClavePorCodigo = new Dictionary<string, string>
    {
        [CredencialAccesoErrores.NoEncontrada.Codigo] = "CredErrorNoEncontrada",
        [CredencialAccesoErrores.EstadoNoAdmite.Codigo] = "CredErrorEstadoNoAdmite",
        [CredencialAccesoErrores.Conflicto.Codigo] = "CredErrorConflicto",
        [CredencialAccesoErrores.FaltaValidarDocumento.Codigo] = "CredFaltaValidarDocumento",
        [AutorizacionInboundErrores.SinCapacidad.Codigo] = "CredErrorSinPermiso",
    };

    [Parameter] public Guid ContratoId { get; set; }
    [Parameter] public int Revision { get; set; }
    [Parameter] public Func<string, string?>? AvisoDeOtraFicha { get; set; }

    /// <summary>La razón social de la Empresa contratista del contrato, para los textos que la nombran.</summary>
    [Parameter] public string? Empresa { get; set; }

    [CascadingParameter] private Task<AuthenticationState>? EstadoAutenticacion { get; set; }

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private IStringLocalizer<TextosContratosAcceso> Textos { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;
    [Inject] private NavigationManager Navegacion { get; set; } = default!;

    private CredencialesContratoDto? _datos;
    private bool _cargando = true;
    private bool _errorCarga;
    private Guid _contratoCargado;
    private int _revisionCargada;
    private int _ultimaLectura;

    // «Por validar» exige los roles de su [Authorize] (ArchivoValidacionInboundEndpoints.RolesQueValidan): sin ellos no se ofrece.
    private bool _puedeIrAPorValidar;

    private DialogoCredencial _dialogo = DialogoCredencial.Ninguno;
    private TrabajadorCredencialDto? _sujeto;
    private bool _enProgreso;
    private bool _desmontado;
    private string? _error;
    private bool _errorEmision;

    // Nulo si la relectura retiró el motivo elegido: se vuelve a pedir, sin poner en su lugar otro que nadie ha elegido.
    private MotivoRevocacionCredencial? _motivo = MotivoRevocacionCredencial.PerdidaOExtravio;
    private string? _nombreEmitido;
    private int? _serieEmitida;

    // La relectura trae la credencial que acaba de devolver el comando y sigue valiendo: solo entonces se anuncia la descarga.
    private bool _emitidaVigente;
    private DateTime? _emitidaEnUtc;

    // El aviso de revocación con «Emitir credencial» que sigue a la vista, para retirarlo si una relectura quita el permiso.
    private (Guid Id, TrabajadorCredencialDto Sujeto)? _avisoRevocacion;

    // El guardián del kit: el motivo es el único campo y «Pérdida o extravío» viene elegido.
    private bool MotivoCambiado() => _motivo is not (null or MotivoRevocacionCredencial.PerdidaOExtravio);

    private string NombreEmpresa => string.IsNullOrWhiteSpace(Empresa) ? Textos["EmpresaNoDisponible"].Value : Empresa;

    private string HoraLectura => _datos is null ? string.Empty : _datos.LeidoEnUtc.EnHoraPeninsular().ToString("HH:mm");

    private string FechaHoraEmision => _emitidaEnUtc is { } emitida
        ? Textos["CredFechaHoraEmision", emitida.EnHoraPeninsular()].Value
        : Textos["SinDato"].Value;

    protected override async Task OnParametersSetAsync()
    {
        if (_contratoCargado != ContratoId || _revisionCargada != Revision)
        {
            _revisionCargada = Revision;
            _contratoCargado = ContratoId;
            _puedeIrAPorValidar = await TieneAlgunRolAsync(ArchivoValidacionInboundEndpoints.RolesQueValidan);
            await CargarAsync();
        }
    }

    /// <summary>
    /// El mismo criterio que <c>[Authorize(Roles = …)]</c>: basta uno de los roles del ClaimsPrincipal del circuito. Sin estado
    /// de autenticación, no.
    /// </summary>
    private async Task<bool> TieneAlgunRolAsync(string roles)
    {
        if (EstadoAutenticacion is null)
            return false;

        var usuario = (await EstadoAutenticacion).User;
        return roles.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Any(usuario.IsInRole);
    }

    private async Task CargarAsync()
    {
        _cargando = true;
        _errorCarga = false;
        await LeerAsync();
        _cargando = false;
    }

    /// <summary>Vuelve a leer sin pasar por el esqueleto. Si la lectura falla o no se ve, la pantalla lo dice.</summary>
    private async Task LeerAsync()
    {
        var lectura = ++_ultimaLectura;
        try
        {
            var datos = await Mediator.Send(new ObtenerCredencialesContratoAccesoQuery(ContratoId));
            if (lectura != _ultimaLectura) return;
            _datos = datos;
            _errorCarga = _datos is null;
        }
        catch (Exception)
        {
            if (lectura != _ultimaLectura) return;
            _datos = null;
            _errorCarga = true;
        }

        RetirarAccionesSinPermiso();
    }

    /// <summary>
    /// Tras cada lectura, propia de la acción o no: cierra el diálogo cuya acción ya no admite la fila y, si esa acción había
    /// fallado, pasa su error a un aviso. El diálogo de revocar que sigue abierto pierde «Fin de la relación» si la fila ya no lo
    /// permite. El diálogo de «Credencial emitida» se queda: solo informa de lo hecho.
    /// </summary>
    private void RetirarAccionesSinPermiso()
    {
        if (_sujeto is { } sujeto && !AdmiteElDialogo(sujeto))
        {
            _dialogo = DialogoCredencial.Ninguno;
            AvisarErrorSinDialogo();
        }
        else if (_dialogo == DialogoCredencial.Revocar && _motivo == MotivoRevocacionCredencial.FinDeLaRelacion
            && _sujeto is { } revocado && !PermiteFin(revocado))
        {
            _motivo = null;
        }

        if (_avisoRevocacion is { } aviso && !PuedeEmitir(FilaDe(aviso.Sujeto)))
            RetirarAvisoRevocacion();
    }

    /// <summary>
    /// Si la última lectura admite la acción del diálogo abierto. Regenerar y revocar actúan sobre la credencial que enseña el
    /// diálogo: otra versión no lo cierra (se reintenta con la que se vio y decide el Command), otra credencial sí.
    /// </summary>
    private bool AdmiteElDialogo(TrabajadorCredencialDto sujeto)
    {
        if (_dialogo is DialogoCredencial.Ninguno or DialogoCredencial.Emitida)
            return true;

        var fila = FilaDe(sujeto);
        if (_dialogo == DialogoCredencial.Emitir)
            return PuedeEmitir(fila);

        return _datos is { PuedeGestionar: true } && fila?.Credencial is { } actual && actual.Id == sujeto.Credencial?.Id
            && (_dialogo == DialogoCredencial.Regenerar ? fila.PuedeRegenerar : fila.PuedeRevocar);
    }

    private void RetirarAvisoRevocacion()
    {
        if (_avisoRevocacion is { } aviso)
            ToastService.Descartar(aviso.Id);
        _avisoRevocacion = null;
    }

    /// <summary>La fila y el aviso tras revocar usan la misma decisión de la consulta.</summary>
    private bool PuedeEmitir(TrabajadorCredencialDto? fila) =>
        _datos is { PuedeGestionar: true }
        && fila is { PuedeEmitir: true, Credencial: not { Estado: EstadoCredencialAcceso.Emitida } };

    private static bool TieneCredencialQueVale(TrabajadorCredencialDto fila) =>
        fila is { Credencial.Estado: EstadoCredencialAcceso.Emitida, RequiereReemision: false };

    private string? ErrorPendiente => _errorEmision ? Textos["CredErrorEmitirTitulo"].Value : _error;

    /// <summary>El error de una acción cuyo diálogo se ha cerrado va a un aviso, una sola vez.</summary>
    private void AvisarErrorSinDialogo()
    {
        if (ErrorPendiente is not { } error)
            return;

        ToastService.Mostrar(AvisoDeOtraFicha?.Invoke(error) ?? error, TonoToast.Error);
        _error = null;
        _errorEmision = false;
    }

    /// <summary>
    /// El Command ha rechazado la acción: se guarda el error y se relee la ficha. Qué pasa con el diálogo lo decide
    /// <see cref="RetirarAccionesSinPermiso"/>, igual para emitir, regenerar y revocar.
    /// </summary>
    private async Task ReleerTrasFalloAsync(Error error)
    {
        _error = TextoError(error);
        await LeerAsync();
    }

    private string TextoError(Error error) => Textos[ClavePorCodigo.GetValueOrDefault(error.Codigo, "ErrorAccion")];

    internal static string ClaveEstado(CredencialResumenDto? credencial) => credencial?.Estado switch
    {
        EstadoCredencialAcceso.Revocada => "CredRevocada",
        EstadoCredencialAcceso.Caducada => "CredCaducada",
        _ => "CredSinEmitir",
    };

    internal static string ClaveMotivo(MotivoRevocacionCredencial motivo) => motivo switch
    {
        MotivoRevocacionCredencial.PerdidaOExtravio => "CredMotivoPerdidaOExtravio",
        MotivoRevocacionCredencial.UsoIndebido => "CredMotivoUsoIndebido",
        MotivoRevocacionCredencial.FinDeLaRelacion => "CredMotivoFinDeLaRelacion",
        _ => "CredMotivoOtro",
    };

    /// <summary>Fecha y motivo de la revocación, si la hubo.</summary>
    private string? DetalleNoVigente(TrabajadorCredencialDto fila)
    {
        if (fila.Credencial is { Estado: EstadoCredencialAcceso.Revocada, RevocadaEnUtc: { } revocada, Motivo: { } motivo })
            return Textos["CredRevocadaDetalle", ContratoAccesoUi.Fecha(DiaDeNegocio.De(revocada)),
                Textos[ClaveMotivo(motivo)].Value.ToLowerInvariant()];
        return null;
    }

    // La serie de la emisión siguiente es la siguiente a la más alta que tuvo el Trabajador (EmitirCredencialCommand): la
    // credencial que trae la lectura, si no está Emitida, es la más reciente, y su serie es la más alta.
    private static int SerieSiguiente(TrabajadorCredencialDto fila) => (fila.Credencial?.Serie ?? 0) + 1;

    private static int SerieVigente(TrabajadorCredencialDto fila) => fila.Credencial?.Serie ?? 0;

    private void Abrir(TrabajadorCredencialDto fila, DialogoCredencial dialogo)
    {
        // Con una operación en vuelo no se cambia de Trabajador: su resultado se enseñaría con el nombre de otro.
        if (_enProgreso)
            return;

        _sujeto = fila;
        _error = null;
        _errorEmision = false;
        _motivo = MotivoRevocacionCredencial.PerdidaOExtravio;
        _dialogo = dialogo;
    }

    private void AbrirEmitir(TrabajadorCredencialDto fila) => Abrir(fila, DialogoCredencial.Emitir);

    private void AbrirRegenerar(TrabajadorCredencialDto fila) => Abrir(fila, DialogoCredencial.Regenerar);

    private void AbrirRevocar(TrabajadorCredencialDto fila) => Abrir(fila, DialogoCredencial.Revocar);

    private void CerrarDialogo(bool visible)
    {
        if (!visible && !_enProgreso)
            _dialogo = DialogoCredencial.Ninguno;
    }

    private void IrAPorValidar() => Navegacion.NavigateTo("/inbound/validacion");

    private async Task ActualizarTrasErrorAsync()
    {
        _dialogo = DialogoCredencial.Ninguno;
        await CargarAsync();
    }

    private async Task EmitirAsync()
    {
        if (_sujeto is not { } sujeto)
            return;

        await EjecutarAsync(async () =>
        {
            var resultado = await Mediator.Send(new EmitirCredencialCommand(sujeto.TenantOrigenId, sujeto.TrabajadorOrigenId));
            if (!resultado.EsExitoso)
            {
                // «Ya emitida» y el choque de versión se resuelven actualizando: la credencial que existe no se pisa.
                if (resultado.Error.Equals(CredencialAccesoErrores.YaEmitida) || resultado.Error.Equals(CredencialAccesoErrores.Conflicto))
                {
                    _errorEmision = true;
                    return;
                }

                await ReleerTrasFalloAsync(resultado.Error);
                return;
            }

            await LeerAsync();
            if (AvisoDeOtraFicha?.Invoke(Textos["CredEmitidaTitulo"]) is { } aviso)
            {
                ToastService.Mostrar(aviso, TonoToast.Exito);
                return;
            }
            // Otra persona pudo revocarla o emitir otra mientras se releía: su serie y su fecha no son las de esta emisión.
            var fila = FilaDe(sujeto);
            var emitida = fila?.Credencial is { } leida && leida.Id == resultado.Valor ? leida : null;
            // El diálogo de éxito habla del Trabajador de esta emisión, capturado al empezarla, no del que haya en _sujeto.
            _nombreEmitido = sujeto.Nombre;
            _serieEmitida = emitida?.Serie;
            _emitidaVigente = emitida is not null && TieneCredencialQueVale(fila!);
            _emitidaEnUtc = emitida?.EmitidaEnUtc;
            _dialogo = DialogoCredencial.Emitida;
        });
    }

    private async Task RegenerarAsync()
    {
        if (_sujeto is not { Credencial: { } credencial } sujeto)
            return;

        await EjecutarAsync(async () =>
        {
            // La versión que vio el diálogo: si ya no es la vigente, el Command responde conflicto y no regenera otra serie.
            var resultado = await Mediator.Send(new RegenerarCredencialCommand(credencial.Id, credencial.Version));
            if (!resultado.EsExitoso)
            {
                await ReleerTrasFalloAsync(resultado.Error);
                return;
            }

            _dialogo = DialogoCredencial.Ninguno;
            var mensaje = Textos["CredToastRegenerada", resultado.Valor, SerieVigente(sujeto)].Value;
            ToastService.Mostrar(AvisoDeOtraFicha?.Invoke(mensaje) ?? mensaje, TonoToast.Exito);
            await LeerAsync();
        });
    }

    private async Task RevocarAsync()
    {
        if (_sujeto is not { Credencial: { } credencial } sujeto || _motivo is not { } motivo)
            return;

        var contratoFinalizado = motivo == MotivoRevocacionCredencial.FinDeLaRelacion ? _contratoCargado : (Guid?)null;
        await EjecutarAsync(async () =>
        {
            var resultado = await Mediator.Send(new RevocarCredencialCommand(credencial.Id, motivo, credencial.Version)
            {
                ContratoFinalizadoId = contratoFinalizado
            });
            if (!resultado.EsExitoso)
            {
                await ReleerTrasFalloAsync(resultado.Error);
                return;
            }

            _dialogo = DialogoCredencial.Ninguno;
            await LeerAsync();
            var mensaje = Textos["CredToastRevocada", Textos[ClaveMotivo(motivo)].Value.ToLowerInvariant()];
            RetirarAvisoRevocacion();
            // «Emitir credencial» solo si la relectura deja emitir a ese Trabajador; si no, el aviso no ofrece nada.
            if (AvisoDeOtraFicha?.Invoke(mensaje) is { } anterior)
            {
                ToastService.Mostrar(anterior, TonoToast.Exito);
            }
            else if (!_desmontado && PuedeEmitir(FilaDe(sujeto)))
            {
                ToastService.Mostrar(mensaje, TonoToast.Exito, Textos["CredEmitir"], () => EmitirTrasRevocarAsync(sujeto));
                if (ToastService.Mensajes.LastOrDefault() is { } aviso)
                    _avisoRevocacion = (aviso.Id, sujeto);
            }
            else
            {
                ToastService.Mostrar(mensaje, TonoToast.Exito);
            }
        });
    }

    private TrabajadorCredencialDto? FilaDe(TrabajadorCredencialDto sujeto) => _datos?.Trabajadores.FirstOrDefault(t =>
        t.TenantOrigenId == sujeto.TenantOrigenId && t.TrabajadorOrigenId == sujeto.TrabajadorOrigenId);

    /// <summary>
    /// La acción del aviso de revocación: abre la emisión del mismo Trabajador con la lectura ya actualizada. Con una operación
    /// en vuelo no hace nada (el diálogo abierto es el de esa operación), ni si la lectura ya no deja emitirle.
    /// </summary>
    private Task EmitirTrasRevocarAsync(TrabajadorCredencialDto sujeto) => InvokeAsync(() =>
    {
        _avisoRevocacion = null;
        if (_enProgreso)
            return;

        if (FilaDe(sujeto) is { } fila && PuedeEmitir(fila))
            AbrirEmitir(fila);
        StateHasChanged();
    });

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
            _error = Textos["ErrorAccion"];
        }
        finally
        {
            _enProgreso = false;
        }

        // Otra lectura pudo cerrar el diálogo con la acción en vuelo, antes de que hubiera error que enseñar.
        if (_dialogo == DialogoCredencial.Ninguno)
            AvisarErrorSinDialogo();
        else if (ErrorPendiente is { } error && AvisoDeOtraFicha?.Invoke(error) is { } aviso)
            ToastService.Mostrar(aviso, TonoToast.Error);
    }

    public void Dispose()
    {
        _desmontado = true;
        RetirarAvisoRevocacion();
        GC.SuppressFinalize(this);
    }
}
