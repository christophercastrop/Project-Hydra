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
/// Para marcar a un Trabajador concreto, su asignación al Centro actual del contrato debe estar pendiente de confirmar o
/// confirmada. La comprobación de sí o no exige que el Cliente empresarial esté en cartera, sin exigir visibilidad del Centro.
/// Si el contrato aún no ha empezado o está suspendido, C1-C3 impide comprobar la asignación y el marcado individual devuelve
/// <see cref="NoAplicaRequisitoErrores.TrabajadorNoAsignado"/> incluso con una asignación confirmada.
/// Los vehículos y las máquinas aún carecen de modelo de asignación.
/// El requisito tiene que ser de una plantilla que quien marca ve, con el criterio de las lecturas de
/// plantillas (<see cref="PlantillaRequisitosAutorizacion"/>), y que alcanza al contrato (<see cref="PlantillasQueAlcanzanContrato"/>). El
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
    DateOnly? VigenteHasta = null,
    DateOnly? DesdeMostrado = null) : ICommand<Guid>, IComandoInbound;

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
    IPlantillasRequisitosQueryContext plantillasContext, IContratosAccesoQueryContext contratosContext,
    IDocumentosQueryContext documentosContext, IAlcanceDatosService alcanceDatos, ITransaccionDeComando transaccion,
    IUnitOfWork unitOfWork, ICurrentUserService currentUserService, TimeProvider reloj, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<MarcarNoAplicaRequisitoCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(MarcarNoAplicaRequisitoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        // El día es el de la petición y se lee una sola vez: un reintento que pasa la medianoche guarda el mismo.
        var hoy = DiaDeNegocio.Hoy(reloj);
        if (request.DesdeMostrado is { } desde && desde != hoy)
            return Result.Fallo<Guid>(NoAplicaRequisitoErrores.DiaCambiado);
        var id = Guid.Empty;
        // En una transacción para que un choque con la exclusión por periodo (23P01) deshaga y vacíe el contexto.
        var resultado = await transaccion.EjecutarAsync(async ct =>
        {
            var marcado = await MarcarAsync(request, hoy, ct);
            if (marcado.EsFallido)
                return Result.Fallo(marcado.Error);
            id = marcado.Valor;
            return Result.Exito();
        }, cancellationToken);

        return resultado.EsFallido ? Result.Fallo<Guid>(resultado.Error) : Result.Exito(id);
    }

    private async Task<Result<Guid>> MarcarAsync(
        MarcarNoAplicaRequisitoCommand request, DateOnly hoy, CancellationToken cancellationToken)
    {
        // Bloqueado frente al cierre hasta el COMMIT: un cierre en curso se espera y entonces el contrato se lee cerrado.
        var contrato = await contratos.ObtenerBloqueandoCierreAsync(request.ContratoAccesoId, cancellationToken);
        if (contrato is null || !await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken))
            return Result.Fallo<Guid>(ContratoAccesoErrores.NoEncontrado);
        if (contrato.EstadoEfectivo is EstadoContratoAcceso.Finalizado or EstadoContratoAcceso.Cancelado or EstadoContratoAcceso.Rechazado)
            return Result.Fallo<Guid>(NoAplicaRequisitoErrores.ContratoCerrado);

        // El filtro global de Tenant y la RLS acotan las lecturas al Tenant actual; dentro de él, el requisito tiene que ser
        // activo y de una plantilla que quien marca ve, con el mismo criterio que las lecturas de plantillas, y que alcanza al
        // contrato. Uno ajeno al contrato o de una plantilla fuera de su cartera responde lo mismo que uno que no existe.
        var requisito = await RequisitoDelContratoAsync(contrato, request.RequisitoId, cancellationToken);
        if (requisito is null)
            return Result.Fallo<Guid>(NoAplicaRequisitoErrores.RequisitoNoEncontrado);
        if (!await RespaldoNoAplica.ValidoAsync(request.DocumentoRespaldoId, contrato.ClienteEmpresarialId, documentosContext, cancellationToken))
            return Result.Fallo<Guid>(NoAplicaRequisitoErrores.RespaldoNoEncontrado);

        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null || usuarioId == Guid.Empty)
            return Result.Fallo<Guid>(NoAplicaRequisitoErrores.SinUsuario);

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

        if (ReglaNoAplicaRequisito.ExigeAsignacionAlMarcar(requisito.Entidad, request.SujetoId)
            && !await contratos.ComprobarAsignacionBloqueandoRetiradaAsync(contrato.Id, request.SujetoId!.Value, cancellationToken))
            return Result.Fallo<Guid>(NoAplicaRequisitoErrores.TrabajadorNoAsignado);

        // Q12 sobre los vigentes ese día de este contrato y este requisito: uno retirado con fin hoy sigue vigente hasta mañana. Dos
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
    /// El requisito, si es activo y su plantilla es visible para quien marca
    /// (<see cref="PlantillaRequisitosAutorizacion.FiltroDeLecturaAsync"/>) y alcanza al contrato
    /// (<see cref="PlantillasQueAlcanzanContrato"/>); si no, nulo. Es el mismo universo que enseña la lectura
    /// (<see cref="RequisitosNoAplicaDelContrato"/>). Un requisito de vehículo o maquinaria se admite, para todo
    /// el contrato o para uno concreto (B-16). Hoy la aptitud del Tenant TCE no resuelve requisitos de vehículo o maquinaria y la
    /// lectura del Tenant TEC solo aplica el «No aplica» de todo el contrato: el de un vehículo o máquina concreto se guarda
    /// pero aún no lo lee nadie.
    /// </summary>
    private async Task<RequisitoPlantilla?> RequisitoDelContratoAsync(
        ContratoAcceso contrato, Guid requisitoId, CancellationToken cancellationToken)
    {
        if (await RequisitosNoAplicaDelContrato.PlantillasAsync(
                contrato, alcanceDatos, plantillasContext, contratosContext, cancellationToken) is not { } alcanzan)
            return null;

        var requisito = await RequisitosNoAplicaDelContrato.Requisitos(alcanzan, plantillasContext)
            .Where(r => r.Id == requisitoId)
            .FirstOrDefaultAsync(cancellationToken);
        return requisito?.HistorialEdiciones.ParaContrato(requisito, contrato.OrdenAltaRequisitos);
    }

    /// <summary>La clave de Q12: el sujeto concreto o, si no lo hay, todo el contrato.</summary>
    private static SujetoNoAplica Sujeto(Guid contratoAccesoId, EntidadRequisito entidad, Guid? sujetoId) => sujetoId switch
    {
        null => SujetoNoAplica.DeContratoAcceso(contratoAccesoId),
        { } id when entidad == EntidadRequisito.VehiculoOMaquina => SujetoNoAplica.DeVehiculoOMaquina(id),
        { } id => SujetoNoAplica.DeTrabajador(id),
    };
}
