using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.MarcarNoAplicaRequisito;

/// <summary>
/// El Gestor CAE del Tenant TCE marca «No aplica» sobre un requisito de un contrato de acceso (B-16; tarjeta 19): para todo el
/// contrato (<paramref name="SujetoId"/> nulo) o, en un requisito de Trabajador o de vehículo o máquina, para uno concreto.
/// Vale desde hoy, el día de negocio de Europe/Madrid (Q11), y hasta <paramref name="VigenteHasta"/> o sin fin. Nunca sobre un
/// requisito legal (N1, DL 2026-11-26); el documento de respaldo es obligatorio (D-23). Mientras está vigente, el requisito
/// cuenta como cumplido para ese sujeto y deja de bloquear (Q13): lo aplican la aptitud y las caducidades, que ya leen la tabla.
/// Devuelve el id del «No aplica» creado.
///
/// <para>
/// El sujeto concreto no se valida contra el contrato: la asignación del Trabajador o del vehículo vive en el Tenant TEC, que
/// este Tenant no lee. Uno que no es del contrato no tiene efecto, porque la resolución por capas solo lo aplica a ese sujeto
/// en ese contrato. El requisito tiene que ser de una plantilla que quien marca ve, con el criterio de las lecturas de
/// plantillas (<see cref="PlantillaRequisitosAutorizacion"/>); que esté en las capas del contrato aún no se comprueba. El
/// documento de respaldo tiene que ser un Documento operativo del Cliente empresarial del contrato (<see cref="RespaldoNoAplica"/>).
/// </para>
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record MarcarNoAplicaRequisitoCommand(
    Guid ContratoAccesoId,
    Guid RequisitoId,
    Guid? SujetoId,
    string Motivo,
    string AutorizadoPorNombre,
    string AutorizadoPorCargo,
    Guid DocumentoRespaldoId,
    DateOnly? VigenteHasta = null) : ICommand<Guid>, IComandoInbound;

public class MarcarNoAplicaRequisitoCommandValidator : AbstractValidator<MarcarNoAplicaRequisitoCommand>
{
    public MarcarNoAplicaRequisitoCommandValidator()
    {
        RuleFor(c => c.ContratoAccesoId).NotEmpty();
        RuleFor(c => c.RequisitoId).NotEmpty();
        RuleFor(c => c.SujetoId).NotEqual(Guid.Empty);
        RuleFor(c => c.Motivo).NotEmpty().MaximumLength(ExcepcionRequisito.LongitudMaximaMotivo);
        RuleFor(c => c.AutorizadoPorNombre).NotEmpty().MaximumLength(ExcepcionRequisito.LongitudMaximaAutorizador);
        RuleFor(c => c.AutorizadoPorCargo).NotEmpty().MaximumLength(ExcepcionRequisito.LongitudMaximaAutorizador);
        RuleFor(c => c.DocumentoRespaldoId).NotEmpty();
    }
}

public class MarcarNoAplicaRequisitoCommandHandler(
    IContratoAccesoRepository contratos, IExcepcionRequisitoRepository excepciones,
    IPlantillasRequisitosQueryContext plantillasContext, IDocumentosQueryContext documentosContext,
    IAlcanceDatosService alcanceDatos, ITransaccionDeComando transaccion, IUnitOfWork unitOfWork,
    ICurrentUserService currentUserService, TimeProvider reloj, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<MarcarNoAplicaRequisitoCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(MarcarNoAplicaRequisitoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        var id = Guid.Empty;
        // En una transacción para que un choque con la exclusión por periodo (23P01) deshaga y vacíe el contexto.
        var resultado = await transaccion.EjecutarAsync(async ct =>
        {
            var marcado = await MarcarAsync(request, ct);
            if (marcado.EsFallido)
                return Result.Fallo(marcado.Error);
            id = marcado.Valor;
            return Result.Exito();
        }, cancellationToken);

        return resultado.EsFallido ? Result.Fallo<Guid>(resultado.Error) : Result.Exito(id);
    }

    private async Task<Result<Guid>> MarcarAsync(MarcarNoAplicaRequisitoCommand request, CancellationToken cancellationToken)
    {
        var contrato = await contratos.ObtenerPorIdAsync(request.ContratoAccesoId, cancellationToken);
        if (contrato is null || !await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken))
            return Result.Fallo<Guid>(ContratoAccesoErrores.NoEncontrado);
        if (contrato.EstadoEfectivo is EstadoContratoAcceso.Finalizado or EstadoContratoAcceso.Cancelado or EstadoContratoAcceso.Rechazado)
            return Result.Fallo<Guid>(NoAplicaRequisitoErrores.ContratoCerrado);

        // El filtro global de Tenant y la RLS acotan las dos lecturas al Tenant actual; dentro de él, el requisito tiene que ser
        // de una plantilla que quien marca ve, con el mismo criterio que las lecturas de plantillas. Uno de una plantilla fuera
        // de su cartera responde lo mismo que uno que no existe.
        // shortcut: Marcar no comprueba que el requisito esté en las capas del contrato (un N2 o N3 visible pero ajeno al
        // contrato se puede marcar y su nivel queda en la fila), se cierra cuando exista «requisitos del contrato hoy» y Marcar
        // lo exija.
        var requisito = await RequisitoVisibleAsync(request.RequisitoId, cancellationToken);
        if (requisito is null)
            return Result.Fallo<Guid>(NoAplicaRequisitoErrores.RequisitoNoEncontrado);
        if (!await RespaldoNoAplica.ValidoAsync(request.DocumentoRespaldoId, contrato.ClienteEmpresarialId, documentosContext, cancellationToken))
            return Result.Fallo<Guid>(NoAplicaRequisitoErrores.RespaldoNoEncontrado);

        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null || usuarioId == Guid.Empty)
            return Result.Fallo<Guid>(NoAplicaRequisitoErrores.SinUsuario);

        var hoy = DiaDeNegocio.Hoy(reloj);
        ExcepcionRequisito excepcion;
        try
        {
            excepcion = ExcepcionRequisito.Marcar(
                contrato.Id, requisito, request.SujetoId, request.Motivo, request.AutorizadoPorNombre, request.AutorizadoPorCargo,
                request.DocumentoRespaldoId, usuarioId.Value, ReglaNoAplicaRequisito.ValidarDesde(hoy, hoy), request.VigenteHasta, hoy);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return Result.Fallo<Guid>(NoAplicaRequisitoErrores.NoPermitido(ex.Message));
        }

        // Q12 sobre los vigentes hoy de este contrato y este requisito: uno retirado con fin hoy sigue vigente hasta mañana. Dos
        // peticiones simultáneas pasan las dos esta lectura; la segunda en guardar choca con la exclusión por periodo
        // EX_ExcepcionesRequisito_UnNoAplicaVigente (migración ExcluyeDosNoAplicaVigentes) y responde el mismo duplicado.
        var vigentes = (await plantillasContext.ExcepcionesRequisito.AsNoTracking()
                .Where(e => e.ContratoAccesoId == contrato.Id && e.RequisitoId == requisito.Id)
                .ToListAsync(cancellationToken))
            .Where(e => e.EstaVigente(hoy))
            .Select(e => (e.RequisitoId, Sujeto: Sujeto(e.ContratoAccesoId, requisito.Entidad, e.SujetoId)));
        if (ReglaNoAplicaRequisito.HayDuplicadoActivo(vigentes, requisito.Id, Sujeto(contrato.Id, requisito.Entidad, request.SujetoId)))
            return Result.Fallo<Guid>(NoAplicaRequisitoErrores.Duplicado);

        excepciones.Agregar(excepcion);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (RetirarConFechaContrato.EsSolape(ex))
        {
            return Result.Fallo<Guid>(NoAplicaRequisitoErrores.Duplicado);
        }

        return Result.Exito(excepcion.Id);
    }

    /// <summary>
    /// El requisito, si su plantilla es visible para quien marca (<see cref="PlantillaRequisitosAutorizacion.FiltroDeLecturaAsync"/>);
    /// si no, nulo.
    /// </summary>
    private async Task<RequisitoPlantilla?> RequisitoVisibleAsync(Guid requisitoId, CancellationToken cancellationToken)
    {
        var filtro = await PlantillaRequisitosAutorizacion.FiltroDeLecturaAsync(alcanceDatos, cancellationToken);
        if (filtro is null)
            return null;

        var requisito = await plantillasContext.RequisitosPlantilla.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == requisitoId, cancellationToken);
        if (requisito is null)
            return null;

        var plantillaVisible = await PlantillaRequisitosAutorizacion.AplicarA(plantillasContext.PlantillasRequisitos, filtro)
            .AnyAsync(p => p.Id == requisito.PlantillaId, cancellationToken);
        return plantillaVisible ? requisito : null;
    }

    /// <summary>La clave de Q12: el sujeto concreto o, si no lo hay, todo el contrato.</summary>
    private static SujetoNoAplica Sujeto(Guid contratoAccesoId, EntidadRequisito entidad, Guid? sujetoId) => sujetoId switch
    {
        null => SujetoNoAplica.DeContratoAcceso(contratoAccesoId),
        { } id when entidad == EntidadRequisito.VehiculoOMaquina => SujetoNoAplica.DeVehiculoOMaquina(id),
        { } id => SujetoNoAplica.DeTrabajador(id),
    };
}
