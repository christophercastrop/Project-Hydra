using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActividadesContrato;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnularParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RetirarParticipacionContratoAcceso;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using MediatR;

namespace CaeManager.Application.Inbound.ContratosAcceso;

/// <summary>
/// SQL02 y SQL07: la base decide con su propio reloj y puede rechazar lo que el dominio aceptó con el suyo. La persistencia
/// reconoce solo esos dos rechazos (<see cref="EscrituraRechazadaPorElRelojDeLaBaseException"/>); aquí se traducen al error de
/// dominio del comando, y solo si el rechazo es el que ese comando puede provocar y nombra su propia fila. Cualquier otro fallo
/// se propaga. Va dentro de <c>RestauracionCambiosDeComandoBehavior</c>: el Result fallido hace que descarte los cambios del
/// intento, incluida su auditoría, y la persistencia ya desacopló el lote rechazado.
/// </summary>
internal sealed class RechazoTemporalContratoBehavior<TComando> : IPipelineBehavior<TComando, Result>
    where TComando : ICommand
{
    /// <summary>El mismo texto con el que el dominio niega anular una participación ya empezada (<c>ContratoAcceso</c>).</summary>
    internal const string MensajeParticipacionYaEmpezada =
        "La Empresa contratista ya ha empezado en el contrato de acceso: su participación se retira, no se anula.";

    public async Task<Result> Handle(TComando request, RequestHandlerDelegate<Result> next, CancellationToken cancellationToken)
    {
        try
        {
            return await next(cancellationToken);
        }
        catch (EscrituraRechazadaPorElRelojDeLaBaseException rechazo) when (Traducir(request, rechazo) is { } error)
        {
            return Result.Fallo(error);
        }
    }

    private static Error? Traducir(TComando comando, EscrituraRechazadaPorElRelojDeLaBaseException rechazo) =>
        (comando, rechazo.Rechazo) switch
        {
            (AnularParticipacionContratoAccesoCommand anular, RechazoTemporalDeLaBase.ParticipacionYaEmpezada)
                when anular.ParticipacionId == rechazo.FilaId => ParticipacionYaEmpezada(),
            (RetirarParticipacionContratoAccesoCommand retirar, RechazoTemporalDeLaBase.ParticipacionYaEmpezada)
                when retirar.ParticipacionId == rechazo.FilaId => ParticipacionYaEmpezada(),
            (QuitarActividadContratoCommand quitar, RechazoTemporalDeLaBase.CierreDeActividadFueraDeHora)
                when quitar.ActividadContratoId == rechazo.FilaId =>
                ActividadContratoErrores.Invalida(ContratoAccesoErrores.VersionRequerida.Mensaje),
            _ => null,
        };

    private static Error ParticipacionYaEmpezada() => ContratoAccesoErrores.TransicionNoPermitida(MensajeParticipacionYaEmpezada);
}
