using CaeManager.Application.Inbound.AccesoFisico.Credenciales;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.ContratosAcceso.Components;

/// <summary>
/// Credenciales de los Trabajadores de un contrato de acceso (tableros 3.1, 3.3, 3.4 y 3.5). Emitir es la acción de la fila;
/// regenerar y revocar viven en su menú y solo valen para una credencial Emitida. Un error de «ya emitida» o de cambio
/// simultáneo no pisa nada: se pide actualizar la ficha.
///
/// <para>
/// <b>Huecos declarados frente a la maqueta.</b> La lectura no da el puesto ni el documento del Trabajador ni los Centros
/// donde valdrá la credencial (la cartera del actor no se amplía para listarlos), ni quién emitió: el diálogo no los enseña.
/// </para>
/// </summary>
public partial class PanelCredencialesContrato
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

    [Parameter] public Guid ContratoId { get; set; }

    /// <summary>La razón social de la Empresa contratista del contrato, para los textos que la nombran.</summary>
    [Parameter] public string? Empresa { get; set; }

    [Inject] private IMediator Mediator { get; set; } = default!;
    [Inject] private IStringLocalizer<TextosContratosAcceso> Textos { get; set; } = default!;
    [Inject] private ToastService ToastService { get; set; } = default!;
    [Inject] private NavigationManager Navegacion { get; set; } = default!;

    private CredencialesContratoDto? _datos;
    private bool _cargando = true;
    private bool _errorCarga;
    private Guid _contratoCargado;

    private DialogoCredencial _dialogo = DialogoCredencial.Ninguno;
    private TrabajadorCredencialDto? _sujeto;
    private bool _enProgreso;
    private string? _error;
    private bool _errorEmision;
    private MotivoRevocacionCredencial _motivo = MotivoRevocacionCredencial.PerdidaOExtravio;
    private int _serieEmitida;
    private DateTime? _emitidaEnUtc;

    // El guardián del kit: el motivo es el único campo y «Pérdida o extravío» viene elegido.
    private bool MotivoCambiado() => _motivo != MotivoRevocacionCredencial.PerdidaOExtravio;

    private string NombreEmpresa => string.IsNullOrWhiteSpace(Empresa) ? Textos["EmpresaNoDisponible"].Value : Empresa;

    private string HoraLectura => _datos is null ? string.Empty : _datos.LeidoEnUtc.EnHoraPeninsular().ToString("HH:mm");

    private string FechaHoraEmision => _emitidaEnUtc is { } emitida
        ? Textos["CredFechaHoraEmision", emitida.EnHoraPeninsular()].Value
        : Textos["SinDato"].Value;

    protected override async Task OnParametersSetAsync()
    {
        if (_contratoCargado != ContratoId)
        {
            _contratoCargado = ContratoId;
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

    /// <summary>Vuelve a leer sin pasar por el esqueleto. Si la lectura falla o no se ve, la pantalla lo dice.</summary>
    private async Task LeerAsync()
    {
        try
        {
            _datos = await Mediator.Send(new ObtenerCredencialesContratoAccesoQuery(ContratoId));
            _errorCarga = _datos is null;
        }
        catch (Exception)
        {
            _errorCarga = true;
        }
    }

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

    /// <summary>La línea bajo el estado de una credencial no vigente: fecha y motivo de la revocación, o por qué no se emite.</summary>
    private string? DetalleNoVigente(TrabajadorCredencialDto fila)
    {
        if (fila.Credencial is { Estado: EstadoCredencialAcceso.Revocada, RevocadaEnUtc: { } revocada, Motivo: { } motivo })
            return Textos["CredRevocadaDetalle", ContratoAccesoUi.Fecha(DiaDeNegocio.De(revocada)),
                Textos[ClaveMotivo(motivo)].Value.ToLowerInvariant()];
        return fila.TieneDocumentoValidado ? null : Textos["CredSinDocumentos"].Value;
    }

    // La serie de la emisión siguiente es la siguiente a la más alta que tuvo el Trabajador (EmitirCredencialCommand): la
    // credencial que trae la lectura, si no está Emitida, es la más reciente, y su serie es la más alta.
    private static int SerieSiguiente(TrabajadorCredencialDto fila) => (fila.Credencial?.Serie ?? 0) + 1;

    private static int SerieVigente(TrabajadorCredencialDto fila) => fila.Credencial?.Serie ?? 0;

    private void Abrir(TrabajadorCredencialDto fila, DialogoCredencial dialogo)
    {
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
                    _errorEmision = true;
                else
                    _error = resultado.Error.Mensaje;
                return;
            }

            await LeerAsync();
            var emitida = _datos?.Trabajadores.FirstOrDefault(t =>
                t.TenantOrigenId == sujeto.TenantOrigenId && t.TrabajadorOrigenId == sujeto.TrabajadorOrigenId)?.Credencial;
            _serieEmitida = emitida?.Serie ?? SerieSiguiente(sujeto);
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
            var resultado = await Mediator.Send(new RegenerarCredencialCommand(credencial.Id));
            if (!resultado.EsExitoso)
            {
                _error = resultado.Error.Mensaje;
                await LeerAsync();
                return;
            }

            _dialogo = DialogoCredencial.Ninguno;
            ToastService.Mostrar(Textos["CredToastRegenerada", resultado.Valor, SerieVigente(sujeto)], TonoToast.Exito);
            await LeerAsync();
        });
    }

    private async Task RevocarAsync()
    {
        if (_sujeto is not { Credencial: { } credencial } sujeto)
            return;

        var motivo = _motivo;
        await EjecutarAsync(async () =>
        {
            var resultado = await Mediator.Send(new RevocarCredencialCommand(credencial.Id, motivo));
            if (!resultado.EsExitoso)
            {
                _error = resultado.Error.Mensaje;
                await LeerAsync();
                return;
            }

            _dialogo = DialogoCredencial.Ninguno;
            await LeerAsync();
            ToastService.Mostrar(
                Textos["CredToastRevocada", Textos[ClaveMotivo(motivo)].Value.ToLowerInvariant()], TonoToast.Exito,
                Textos["CredEmitir"], () => EmitirTrasRevocarAsync(sujeto));
        });
    }

    /// <summary>La acción del aviso de revocación: abre la emisión del mismo Trabajador con la lectura ya actualizada.</summary>
    private Task EmitirTrasRevocarAsync(TrabajadorCredencialDto sujeto) => InvokeAsync(() =>
    {
        var fila = _datos?.Trabajadores.FirstOrDefault(t =>
            t.TenantOrigenId == sujeto.TenantOrigenId && t.TrabajadorOrigenId == sujeto.TrabajadorOrigenId);
        if (fila is not null && _datos!.PuedeGestionar)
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
    }
}
