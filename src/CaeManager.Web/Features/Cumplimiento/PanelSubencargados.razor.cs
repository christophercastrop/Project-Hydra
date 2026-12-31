using CaeManager.Application.Cumplimiento.Subencargados;
using CaeManager.Domain.Cumplimiento.Subencargados;
using Microsoft.AspNetCore.Components;

namespace CaeManager.Web.Features.Cumplimiento;

public partial class PanelSubencargados
{
    [Parameter] public bool Plataforma { get; set; }

    [Parameter] public Guid? TenantPropietarioVistoId { get; set; }

    private enum Accion { Proponer, Avisar, Activar, Retirar, Objetar }
    private sealed record Paso(Accion Accion, SubencargadoDto? Fila);
    private Paso? _pendiente;
    private IReadOnlyList<SubencargadoDto>? _filas;
    private string? _error, _resultado;
    private string _nombre = "", _finalidad = "", _ubicacion = "", _exclusion = "", _motivo = "";
    private bool _ocupado;

    private int LimiteMotivo => _pendiente?.Accion == Accion.Objetar
        ? ObjecionSubencargado.LongitudMaximaMotivo : Subencargado.LongitudMaximaMotivo;

    private static bool Valido(string texto, int limite) => !string.IsNullOrWhiteSpace(texto) && texto.Trim().Length <= limite;

    private bool PuedeConfirmar => !_ocupado && _pendiente is { } paso && (paso.Accion switch
    {
        Accion.Proponer => Plataforma && (_exclusion is "Ia" or "Resolucion")
            && Valido(_nombre, Subencargado.LongitudMaximaNombre) && Valido(_finalidad, Subencargado.LongitudMaximaFinalidad)
            && Valido(_ubicacion, Subencargado.LongitudMaximaUbicacion),
        Accion.Objetar or Accion.Retirar => Valido(_motivo, LimiteMotivo),
        _ => true,
    });

    private IEnumerable<Accion> Disponibles(SubencargadoDto fila)
    {
        if (Plataforma)
        {
            if (fila.Estado is EstadoSubencargado.Propuesto or EstadoSubencargado.Avisado)
                yield return Accion.Avisar;
            if (fila.Estado == EstadoSubencargado.Avisado)
                yield return Accion.Activar;
            if (fila.Estado != EstadoSubencargado.Retirado)
                yield return Accion.Retirar;
        }
        else if (fila.TenantPropietarioId.HasValue && fila.TenantPropietarioId == TenantPropietarioVistoId && !fila.Objetado
            && fila.Estado is EstadoSubencargado.Avisado or EstadoSubencargado.Activo)
            yield return Accion.Objetar;
    }

    private void Preparar(Accion accion, SubencargadoDto? fila = null)
    {
        if (_ocupado || _pendiente is not null || _filas is null) return;
        if (fila is null ? accion != Accion.Proponer || !Plataforma : !_filas.Contains(fila) || !Disponibles(fila).Contains(accion))
            return;
        _resultado = _error = null;
        _pendiente = new Paso(accion, fila);
    }

    private void Cancelar()
    {
        if (_ocupado) return;
        _pendiente = null;
        _nombre = _finalidad = _ubicacion = _exclusion = _motivo = "";
    }

    private async Task CargarAsync()
    {
        if (_ocupado || _pendiente is not null) return;
        _ocupado = true;
        _error = _resultado = null;
        try { await LeerAsync(); }
        finally { _ocupado = false; }
    }

    private string Mensaje(string codigo) => codigo switch
    {
        "Subencargado.SinDobleFactor" or "Subencargado.TotpNoVerificado" => T["Verificacion"],
        "Subencargado.SinUsuario" or "Subencargado.SoloActorDePlataforma"
            or "Subencargado.SoloAdministradorDelTenantPropietario" => T["Acceso"],
        "Subencargado.NoActivable" or "Subencargado.AltaDeTenantDuranteLaActivacion" =>
            T["Plazo", Subencargado.PlazoMinimoAviso.Days],
        "Subencargado.YaObjetado" => T["Objetado"],
        "Subencargado.YaRetirado" or "Subencargado.NoEncontrado" or "Subencargado.NoSeAvisa"
            or "Subencargado.NoAdmiteObjecion" or "Concurrencia.Conflicto" => T["Cambio"],
        _ => T["ErrorOperacion"]
    };

    private async Task LeerAsync()
    {
        _filas = null;
        try
        {
            var lectura = await Catalogo.ListarAsync(Plataforma, TenantPropietarioVistoId);
            if (lectura.EsFallido) _error = Mensaje(lectura.Error.Codigo);
            else _filas = lectura.Valor;
        }
        catch (Exception)
        {
            _error = T["ErrorLectura"];
        }
    }

    private async Task ConfirmarAsync(Paso paso)
    {
        if (!ReferenceEquals(_pendiente, paso) || !PuedeConfirmar) return;
        _ocupado = true;
        _filas = null;
        try
        {
            await EjecutarAsync(paso);
            if (_error is null) await LeerAsync();
        }
        catch (Exception)
        {
            _error = T["Incierto"];
        }
        finally
        {
            _ocupado = false;
            Cancelar();
        }
    }

    private async Task EjecutarAsync(Paso paso)
    {
        if (paso.Accion == Accion.Proponer)
        {
            var ia = _exclusion == "Ia";
            var propuesta = await Mediator.Send(new ProponerSubencargadoCommand(_nombre.Trim(), _finalidad.Trim(),
                _ubicacion.Trim(), ia, ia ? ConmutadorExclusionSubencargado.Ia : null));
            if (propuesta.EsFallido) _error = Mensaje(propuesta.Error.Codigo);
            else _resultado = T["Propuesta", propuesta.Valor];
            return;
        }

        var fila = paso.Fila ?? throw new InvalidOperationException();
        switch (paso.Accion)
        {
            case Accion.Avisar:
                var aviso = await Mediator.Send(new AvisarCambioSubencargadoCommand(fila.Id));
                if (aviso.EsFallido) _error = Mensaje(aviso.Error.Codigo);
                else
                {
                    var balance = aviso.Valor;
                    object[] recuentos = [balance.TenantsAvisados, balance.TenantsYaAvisados,
                        balance.TenantsSinConfirmar, balance.TenantsSinDestinatario];
                    _resultado = balance.Interrumpido ? T["BalanceInterrumpido", recuentos] : T["Balance", recuentos];
                }
                break;
            case Accion.Activar:
                var activacion = await Mediator.Send(new ActivarSubencargadoCommand(fila.Id));
                if (activacion.EsFallido) _error = Mensaje(activacion.Error.Codigo);
                else _resultado = T["Activado"];
                break;
            case Accion.Retirar:
                var retirada = await Mediator.Send(new RetirarSubencargadoCommand(fila.Id, _motivo.Trim(), fila.Version));
                if (retirada.EsFallido) _error = Mensaje(retirada.Error.Codigo);
                else _resultado = T["Retirada"];
                break;
            case Accion.Objetar:
                var objecion = await Mediator.Send(new ObjetarSubencargadoCommand(fila.Id, _motivo.Trim(),
                    fila.TenantPropietarioId ?? throw new InvalidOperationException()));
                if (objecion.EsFallido) _error = Mensaje(objecion.Error.Codigo);
                else _resultado = T["Registrada"];
                break;
        }
    }
}
