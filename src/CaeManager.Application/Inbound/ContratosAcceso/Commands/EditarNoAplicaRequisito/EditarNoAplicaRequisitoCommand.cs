using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRequisitosNoAplicaContrato;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.EditarNoAplicaRequisito;

/// <summary>
/// Edita un «No aplica» vigente (tarjeta 19, D-23): motivo, quién lo autoriza, el documento de respaldo y el fin. Retirarlo es
/// esto mismo con <paramref name="VigenteHasta"/> = hoy, el día de negocio de Europe/Madrid: no hay borrado ni estado
/// Retirada. El inicio no cambia (Q11: vale desde que se marcó). Uno vencido no se edita: se marca otro. Sustituye los datos
/// enteros, y unos idénticos a los que ya tiene responden <c>ContratoAcceso.SinCambios</c> sin guardar. El requisito debe
/// seguir admitiendo «No aplica» en el contrato al editar. El cargo y el respaldo son obligatorios, salvo que se dejen los dos
/// vacíos en uno decidido al dar de alta el contrato que aún no los tiene (<see cref="ExcepcionRequisito.MarcarEnElAlta"/>).
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record EditarNoAplicaRequisitoCommand(
    Guid ExcepcionId,
    Guid Version,
    string Motivo,
    string AutorizadoPorNombre,
    string? AutorizadoPorCargo,
    Guid? DocumentoRespaldoId,
    DateOnly? VigenteHasta = null) : ICommand, IComandoInbound;

public class EditarNoAplicaRequisitoCommandValidator : AbstractValidator<EditarNoAplicaRequisitoCommand>
{
    public EditarNoAplicaRequisitoCommandValidator()
    {
        RuleFor(c => c.ExcepcionId).NotEmpty();
        RuleFor(c => c.Version).NotEmpty();
        RuleFor(c => c.Motivo).NotEmpty().MaximumLength(ExcepcionRequisito.LongitudMaximaMotivo);
        RuleFor(c => c.AutorizadoPorNombre).NotEmpty().MaximumLength(ExcepcionRequisito.LongitudMaximaAutorizador);
        RuleFor(c => c.AutorizadoPorCargo).MaximumLength(ExcepcionRequisito.LongitudMaximaAutorizador);
        // Los dos vacíos los admite o rechaza el dominio, que sabe si ya tenía respaldo; uno solo nunca vale.
        RuleFor(c => c.AutorizadoPorCargo).NotEmpty().When(c => c.DocumentoRespaldoId is not null);
        RuleFor(c => c.DocumentoRespaldoId).NotEmpty()
            .When(c => c.DocumentoRespaldoId is not null || !string.IsNullOrWhiteSpace(c.AutorizadoPorCargo));
    }
}

public class EditarNoAplicaRequisitoCommandHandler(
    IExcepcionRequisitoRepository excepciones, IContratoAccesoRepository contratos, IDocumentosQueryContext documentosContext,
    IAlcanceDatosService alcanceDatos, ITransaccionDeComando transaccion, IUnitOfWork unitOfWork, TimeProvider reloj,
    IAutorizacionInbound autorizacionInbound, ISender mediador)
    : IRequestHandler<EditarNoAplicaRequisitoCommand, Result>
{
    public async Task<Result> Handle(EditarNoAplicaRequisitoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        // En una transacción: alargar el fin puede chocar con la exclusión por periodo (23P01), y el fallo deshace y vacía el contexto.
        return await transaccion.EjecutarAsync(ct => EditarAsync(request, ct), cancellationToken);
    }

    private async Task<Result> EditarAsync(EditarNoAplicaRequisitoCommand request, CancellationToken cancellationToken)
    {
        // La autoridad es la del contrato: un «No aplica» de un contrato que no se ve responde lo mismo que uno que no existe.
        var excepcion = await excepciones.ObtenerPorIdAsync(request.ExcepcionId, cancellationToken);
        // Bloqueado frente al cierre hasta el COMMIT: un cierre en curso se espera y entonces el contrato se lee cerrado.
        var contrato = excepcion is null ? null : await contratos.ObtenerBloqueandoCierreAsync(excepcion.ContratoAccesoId, cancellationToken);
        if (excepcion is null || contrato is null
            || !await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken))
            return Result.Fallo(NoAplicaRequisitoErrores.NoEncontrado);

        if (contrato.EstadoEfectivo is EstadoContratoAcceso.Finalizado or EstadoContratoAcceso.Cancelado or EstadoContratoAcceso.Rechazado)
            return Result.Fallo(NoAplicaRequisitoErrores.ContratoCerrado);

        // La versión de la excepción no cambia al anular una Actividad o retirar la plantilla o el requisito.
        var lectura = await mediador.Send(new ObtenerRequisitosNoAplicaContratoQuery(contrato.Id), cancellationToken);
        if (lectura is null || !lectura.Requisitos.Any(r => r.RequisitoId == excepcion.RequisitoId && r.AdmiteNoAplica))
            return Result.Fallo(NoAplicaRequisitoErrores.NoEncontrado);

        if (ConcurrenciaOptimista.Verificar(excepcion, request.Version, "este «No aplica»") is { } conflicto)
            return Result.Fallo(conflicto);

        // El respaldo que ya tenía se conserva aunque luego se haya sustituido; uno nuevo pasa el mismo criterio que al marcar.
        if (request.DocumentoRespaldoId is { } respaldo && respaldo != excepcion.DocumentoRespaldoId
            && !await RespaldoNoAplica.ValidoAsync(respaldo, contrato.ClienteEmpresarialId, documentosContext, cancellationToken))
            return Result.Fallo(NoAplicaRequisitoErrores.RespaldoNoEncontrado);

        var antes = (excepcion.Motivo, excepcion.AutorizadoPorNombre, excepcion.AutorizadoPorCargo, excepcion.DocumentoRespaldoId, excepcion.VigenteHasta);
        try
        {
            excepcion.Editar(
                request.Motivo, request.AutorizadoPorNombre, request.AutorizadoPorCargo, request.DocumentoRespaldoId,
                excepcion.VigenteDesde, request.VigenteHasta, DiaDeNegocio.Hoy(reloj));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return Result.Fallo(NoAplicaRequisitoErrores.NoPermitido(ex.Message));
        }

        // Sin cambio no hay acción que auditar: EF no actualiza la fila y el interceptor no escribiría ninguna.
        if (antes == (excepcion.Motivo, excepcion.AutorizadoPorNombre, excepcion.AutorizadoPorCargo, excepcion.DocumentoRespaldoId, excepcion.VigenteHasta))
            return Result.Fallo(ContratoAccesoErrores.SinCambios);

        // Mientras este está vigente no se marca otro del mismo requisito y sujeto (Q12). Pero una edición que tomó «hoy» antes
        // de la medianoche sobre uno que acaba hoy y alarga su fin puede guardar después de que un Marcar del día siguiente, que
        // ya no lo ve vigente, haya creado otro: se solaparían. Lo impide la exclusión por periodo
        // EX_ExcepcionesRequisito_UnNoAplicaVigente, y se responde como el duplicado de marcar.
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (RetirarConFechaContrato.EsSolape(ex))
        {
            return Result.Fallo(NoAplicaRequisitoErrores.Duplicado);
        }

        return Result.Exito();
    }
}
