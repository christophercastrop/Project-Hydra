using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Visitas.Antelacion;
using CaeManager.Application.Visitas.Commands.QuitarTrabajadorDeVisita;
using CaeManager.Domain.Common;
using CaeManager.Domain.Visitas;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Visitas.Commands.EditarVisita;

/// <summary>
/// <c>TrabajadorIdsAlAbrir</c> contiene la selección devuelta al abrir la edición. Solo esos
/// vínculos se pudieron desmarcar, aunque desde entonces haya aumentado la visibilidad por Trabajador.
/// </summary>
[AreaDelEncargo("Visitas")]
public record EditarVisitaCommand(
    Guid Id, DateOnly FechaInicio, DateOnly FechaFin, IReadOnlyList<Guid> TrabajadorIds, string? Notas,
    Guid Version = default, TimeOnly? HoraEstimadaAcceso = null, IReadOnlyList<Guid>? TrabajadorIdsAlAbrir = null)
    : ICommand;

public class EditarVisitaCommandValidator : AbstractValidator<EditarVisitaCommand>
{
    public EditarVisitaCommandValidator()
    {
        RuleFor(c => c.Id).NotEmpty();

        RuleFor(c => c.FechaFin)
            .GreaterThanOrEqualTo(c => c.FechaInicio)
            .WithMessage("La fecha de fin no puede ser anterior a la fecha de inicio.");

        RuleFor(c => c.TrabajadorIds)
            .NotNull();

        RuleFor(c => c.Notas)
            .MaximumLength(Visita.LongitudMaximaNotas)
            .WithMessage($"Las notas no pueden superar {Visita.LongitudMaximaNotas} caracteres.");
    }
}

public class EditarVisitaCommandHandler(
    IVisitaRepository repositorio, IVisitaTrabajadorRepository visitaTrabajadorRepositorio,
    ITrabajadoresQueryContext trabajadoresContext, ICentrosQueryContext centrosContext, IEmpresasQueryContext empresasContext,
    IEvaluadorExpedienteVisitaService evaluadorExpediente,
    IUnitOfWork unitOfWork, ILogger<EditarVisitaCommandHandler> logger, IAlcanceDatosService alcanceDatos,
    IActorAuditoria? actorAuditoria = null)
    : IRequestHandler<EditarVisitaCommand, Result>
{
    public async Task<Result> Handle(EditarVisitaCommand request, CancellationToken cancellationToken)
    {
        // Alcance de cartera: existir en el Tenant no basta. Solo se edita una
        // Visita cuyo Centro está dentro del alcance de GESTIÓN de quien la edita
        // (su Asignación de Cartera, si es Gestor CAE) —el mismo criterio con el
        // que CrearVisitaCommand decide sobre qué Centro puede crearse—. Fuera de
        // alcance se responde igual que "no existe", y antes de la comprobación de
        // concurrencia, para no revelar qué hay fuera ni su versión.
        //
        // Todos los Trabajadores de la selección enviada deben ser visibles al guardar.
        // Las altas también deben ser admisibles para la Empresa del Centro (S-B-1,
        // TrabajadoresAdmisiblesEnVisita). Las bajas se limitan a los vínculos
        // que se pudieron desmarcar y siguen siendo visibles al guardar.
        var visita = await repositorio.ObtenerPorIdAsync(request.Id, cancellationToken);
        if (visita is null || !await alcanceDatos.CentroParaGestionVisibleAsync(visita.CentroId, cancellationToken))
            return Result.Fallo(Error.Crear("Visita.NoEncontrada", "No encontramos esta visita."));

        // FS-11: una Visita cancelada no se modifica; primero se reactiva.
        if (visita.EstaCancelada)
            return Result.Fallo(Error.Crear("Visita.Cancelada", "Esta visita está cancelada. Reactívala antes de modificarla."));

        if (ConcurrenciaOptimista.Verificar(visita, request.Version, "esta visita") is { } conflicto)
            return Result.Fallo(conflicto);

        var trabajadorIdsDeseados = request.TrabajadorIds.Distinct().ToHashSet();
        // La respuesta a un Id oculto debe ser la misma con y sin vínculo guardado.
        var trabajadoresVisibles = await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);
        if (trabajadoresVisibles is not null && trabajadorIdsDeseados.Any(id => !trabajadoresVisibles.Contains(id)))
            return Result.Fallo(TrabajadoresAdmisiblesEnVisita.NoAdmisible(varios: true));

        var trabajadoresActuales = await visitaTrabajadorRepositorio.ObtenerPorVisitaAsync(visita.Id, cancellationToken);
        var trabajadorIdsActuales = trabajadoresActuales.Select(vt => vt.TrabajadorId).ToHashSet();

        // Verificación de Ids ajenos — ver P0-1 de Project-Hydra-Negocio/MATURITY_REVIEW.md.
        var trabajadorIdsNuevos = trabajadorIdsDeseados.Except(trabajadorIdsActuales).ToList();
        Dictionary<Guid, Domain.Trabajadores.Trabajador>? trabajadoresNuevos = [];
        if (trabajadorIdsNuevos.Count > 0)
        {
            var empresaId = await centrosContext.Centros
                .Where(c => c.Id == visita.CentroId)
                .Select(c => (Guid?)c.EmpresaId)
                .FirstOrDefaultAsync(cancellationToken);
            trabajadoresNuevos = empresaId is { } empresa
                ? await TrabajadoresAdmisiblesEnVisita.CargarAsync(
                    trabajadorIdsNuevos, empresa, trabajadoresContext, empresasContext, alcanceDatos, cancellationToken)
                : null;
        }
        if (trabajadoresNuevos is null)
            return Result.Fallo(TrabajadoresAdmisiblesEnVisita.NoAdmisible(varios: true));

        var trabajadoresQueSalen = trabajadoresActuales.Where(vt =>
            !trabajadorIdsDeseados.Contains(vt.TrabajadorId)
            && (request.TrabajadorIdsAlAbrir is null || request.TrabajadorIdsAlAbrir.Contains(vt.TrabajadorId))).ToList();
        // Si el Trabajador dejó de ser visible desde la apertura, se conserva su vínculo.
        // El guardado aplica los demás cambios y devuelve el resultado habitual, sin aviso específico de esa baja.
        if (trabajadoresVisibles is not null)
            trabajadoresQueSalen.RemoveAll(vt => !trabajadoresVisibles.Contains(vt.TrabajadorId));

        if (trabajadoresActuales.Count - trabajadoresQueSalen.Count + trabajadorIdsNuevos.Count == 0)
            return Result.Fallo(Error.Crear(QuitarTrabajadorDeVisitaCommandHandler.CodigoUltimoTrabajador,
                "La visita debe incluir al menos un trabajador."));

        visita.Actualizar(request.FechaInicio, request.FechaFin, request.Notas, request.HoraEstimadaAcceso);

        foreach (var vt in trabajadoresQueSalen)
            visitaTrabajadorRepositorio.Eliminar(vt);

        // Solo los nuevos llevan la fecha y el Gestor CAE de esta edición: los que ya estaban conservan los suyos.
        var gestionadoPor = trabajadorIdsNuevos.Count > 0 ? await GestorDeLaAsignacion.ActorRealAsync(actorAuditoria) : null;
        foreach (var trabajadorId in trabajadorIdsNuevos)
            visitaTrabajadorRepositorio.Agregar(new VisitaTrabajador(visita.Id, trabajadoresNuevos[trabajadorId], gestionadoPor));

        // La misma regla que añadir o quitar desde el panel: si cambia quién entra, la
        // documentación deja de estar gestionada. Cambiar solo fechas, hora o notas no la borra.
        if (trabajadoresQueSalen.Count > 0 || trabajadorIdsNuevos.Count > 0)
            visita.RegistrarCambioDeTrabajadores();

        await unitOfWork.SaveChangesAsync(cancellationToken);

        // Cambiar la lista de trabajadores o la hora de acceso puede dejar el expediente
        // completo (o cambiar el momento de entrada contra el que se mide).
        try
        {
            await evaluadorExpediente.EvaluarAsync(visita.Id, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "No se pudo evaluar el expediente documental de la visita {VisitaId}. {Diagnostico}",
                visita.Id, DiagnosticoExcepcion.Describir(ex));
        }

        return Result.Exito();
    }
}
