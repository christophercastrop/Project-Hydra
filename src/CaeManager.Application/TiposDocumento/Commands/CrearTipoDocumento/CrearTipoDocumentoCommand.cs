using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Trabajadores;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.TiposDocumento.Commands.CrearTipoDocumento;

[AreaDelEncargo("TiposDocumento")]
public record CrearTipoDocumentoCommand(
    string Nombre,
    int? VigenciaMeses,
    bool AplicaVencimientoAutomatico,
    int Orden,
    AmbitoAplicacion AmbitoAplicacion,
    RequisitoDocumental Requerido,
    NaturalezaJuridica Naturaleza,
    string? Notas,
    string? Descripcion,
    string? CriteriosValidacion,
    string? SeSolicitaA,
    string? Observaciones,
    IReadOnlyList<Guid> CentroIds,
    IReadOnlyList<string>? Aliases = null,
    // Serie por tipo de contratación (solo Ámbito Trabajador). Null = todos, el comportamiento anterior.
    TiposContratacion? TiposContratacionDeSerie = null) : ICommand<Guid>
{
    public bool DeclaroOrdinario { get; init; }
}

public class CrearTipoDocumentoCommandValidator : AbstractValidator<CrearTipoDocumentoCommand>
{
    public CrearTipoDocumentoCommandValidator()
    {
        RuleFor(c => c.Nombre)
            .NotEmpty().WithMessage("El nombre es obligatorio.")
            .MaximumLength(TipoDocumento.LongitudMaximaNombre);

        RuleForEach(c => c.Aliases)
            .MaximumLength(TipoDocumentoAlias.LongitudMaximaTexto)
            .WithMessage($"Un alias no puede superar {TipoDocumentoAlias.LongitudMaximaTexto} caracteres.");

        RuleFor(c => c.VigenciaMeses)
            .GreaterThan(0).WithMessage("La vigencia debe ser mayor que cero.")
            .When(c => c.VigenciaMeses is not null);

        RuleFor(c => c.VigenciaMeses)
            .NotNull().WithMessage("Un tipo de documento con vencimiento automático debe tener una vigencia en meses.")
            .When(c => c.AplicaVencimientoAutomatico);

        RuleFor(c => c.Notas).MaximumLength(TipoDocumento.LongitudMaximaNotas);
        RuleFor(c => c.Descripcion).MaximumLength(TipoDocumento.LongitudMaximaDescripcion);
        RuleFor(c => c.CriteriosValidacion).MaximumLength(TipoDocumento.LongitudMaximaCriteriosValidacion);
        RuleFor(c => c.SeSolicitaA).MaximumLength(TipoDocumento.LongitudMaximaSeSolicitaA);

        RuleFor(c => c.TiposContratacionDeSerie)
            .Must(t => t is null || (t.Value & TiposContratacion.Todos) != TiposContratacion.Ninguno)
            .WithMessage("Marca al menos un tipo de contratación al que se pide de serie este documento.");
        RuleFor(c => c.Observaciones).MaximumLength(TipoDocumento.LongitudMaximaObservaciones);
    }
}

/// <summary>
/// Alta de un tipo de documento desde la interfaz. Uno de ámbito Trabajador nace como dato personal corriente, así que el
/// Tenant del Cliente empresarial autorizado puede leer sus documentos, salvo que el nombre o un alias sugiera información
/// médica (<see cref="IndiciosDeDatoDeSalud"/>); en ese caso, y en los demás ámbitos, nace protegido como dato de salud. No se
/// pregunta (Chris, 2026-12-19). La lectura por IA nace siempre apagada: la enciende el Administrador.
/// </summary>
public class CrearTipoDocumentoCommandHandler(
    ITipoDocumentoRepository repositorio, ITipoDocumentoCentroRepository tipoDocumentoCentroRepositorio,
    ICentrosQueryContext centrosContext, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork,
    ICurrentUserService currentUserService, IInvalidadorAlcance invalidadorAlcance,
    IActorAuditoria? actor = null)
    : IRequestHandler<CrearTipoDocumentoCommand, Result<Guid>>
{
    // Application no puede referenciar Infrastructure.Identity.Roles — mismo motivo que en AutorizacionEscrituraBehavior.
    private const string RolAdministrador = "Administrador";

    private static readonly Error SoloAdministrador =
        Error.Crear("TipoDocumento.SoloAdministrador", "Solo un Administrador puede crear tipos de documento.");

    public async Task<Result<Guid>> Handle(CrearTipoDocumentoCommand request, CancellationToken cancellationToken)
    {
        if (await currentUserService.ObtenerRolEfectivoAsync() != RolAdministrador)
            return Result.Fallo<Guid>(SoloAdministrador);

        if (await repositorio.ExisteConNombreAsync(request.Nombre, cancellationToken: cancellationToken))
            return Result.Fallo<Guid>(Error.Crear("TipoDocumento.NombreDuplicado", "Ya existe un tipo de documento con este nombre."));

        // Verificación de Ids ajenos — ver P0-1 de Project-Hydra-Negocio/MATURITY_REVIEW.md
        // (hallazgo de la auditoría de PR #48: quedó fuera del barrido original
        // pese a que TipoDocumentoCentro ya recibió FK real en el mismo commit).
        var centroIds = request.CentroIds.Distinct().ToList();
        var centrosEncontrados = request.AmbitoAplicacion == AmbitoAplicacion.Trabajador
            ? await centrosContext.Centros.Where(c => centroIds.Contains(c.Id)).CountAsync(cancellationToken)
            : 0;

        if (request.AmbitoAplicacion == AmbitoAplicacion.Trabajador)
        {
            // Asignación de Cartera: marcar un Centro aquí le impone Documentación requerida, lo mismo
            // que EstablecerDocumentacionRequeridaCentroCommand; fuera de la cartera de gestión el Centro
            // «no existe».
            var centrosDeGestion = await alcanceDatos.ObtenerCentroIdsParaGestionAsync(cancellationToken);

            if (centrosEncontrados != centroIds.Count || (centrosDeGestion is not null && !centroIds.All(centrosDeGestion.Contains)))
                return Result.Fallo<Guid>(Error.Crear("TipoDocumento.CentroNoEncontrado", "Alguno de los centros seleccionados no existe."));
        }

        // Otra vez después de todas las consultas y justo antes de escribir, sin el alcance memoizado: la Asignación de
        // Operación de la que sale el rol pudo revocarse mientras tanto, igual que en la edición. No toma el candado de ella:
        // un tipo recién creado no tiene Documentos que acreditar, y ese candado es de Outbound, del que el Núcleo no puede
        // empezar a depender.
        invalidadorAlcance.Invalidar();
        if (await currentUserService.ObtenerRolEfectivoAsync() != RolAdministrador)
            return Result.Fallo<Guid>(SoloAdministrador);

        if (request.DeclaroOrdinario && (request.AmbitoAplicacion != AmbitoAplicacion.Empresa
            || !await AltaManualTipoDocumento.AdmiteDeclaracionAsync(actor, request.AmbitoAplicacion,
                request.Nombre, request.Aliases, [request.Descripcion, request.CriteriosValidacion, request.Notas,
                    request.Observaciones, request.SeSolicitaA])))
            return Result.Fallo<Guid>(AltaManualTipoDocumento.DeclaracionDenegada);

        var tipoDocumento = AltaManualTipoDocumento.Crear(request);
        repositorio.Agregar(tipoDocumento);

        if (request.AmbitoAplicacion == AmbitoAplicacion.Trabajador)
        {
            foreach (var centroId in request.CentroIds.Distinct())
                tipoDocumentoCentroRepositorio.Agregar(new TipoDocumentoCentro(tipoDocumento.Id, centroId));
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito(tipoDocumento.Id);
    }
}

public static class DeclaracionOrdinariaDeAlta
{
    // Pendiente del delegado de protección de datos. Ningún ajuste de explotación puede activarla.
    public static bool Disponible => false;
}

/// <summary>La declaración y los indicios se comprueban en el alta. Para un tipo existente manda su sensibilidad guardada.</summary>
internal static class AltaManualTipoDocumento
{
    internal static readonly Error DeclaracionDenegada = Error.Crear(
        "TipoDocumento.DeclaracionDenegada", "No se puede declarar este documento como ordinario. Se mantiene la protección.");

    internal static async Task<bool> AdmiteDeclaracionAsync(IActorAuditoria? actor, AmbitoAplicacion ambito,
        string nombre, IReadOnlyList<string>? aliases, IEnumerable<string?> detalles)
    {
        if (!DeclaracionOrdinariaDeAlta.Disponible || actor is null) return false;
        return AdmiteDeclaracion(await actor.ObtenerAsync(), ambito, nombre, aliases, detalles);
    }

    internal static bool AdmiteDeclaracion(ActorAuditoria identidad, AmbitoAplicacion ambito,
        string nombre, IReadOnlyList<string>? aliases, IEnumerable<string?> detalles) =>
        identidad.ResolverTipoActor() == TipoActor.Persona
        && identidad.ActorRealUsuarioId is { } autor && autor != Guid.Empty && identidad.UsuarioSimuladoId is null
        && identidad.Via is TipoViaAcceso.Normal or TipoViaAcceso.OperacionDelegada or TipoViaAcceso.EncargoAdministracion
        && ambito is AmbitoAplicacion.Empresa or AmbitoAplicacion.Trabajador
        && SensibilidadInicial(nombre, ambito, aliases, detalles) == SensibilidadDocumental.DatosPersonales;

    private static SensibilidadDocumental SensibilidadInicial(string nombre, AmbitoAplicacion ambito,
        IReadOnlyList<string>? aliases, IEnumerable<string?>? declaracion = null) =>
        IndiciosDeDatoDeSalud.SensibilidadAlCrear(ambito, [nombre, .. aliases ?? [], .. declaracion ?? []],
            declaracionOrdinaria: declaracion is not null);

    internal static bool NaceriaProtegidoSinAlias(string nombre, AmbitoAplicacion ambito) =>
        SensibilidadInicial(nombre, ambito, null) == SensibilidadDocumental.CategoriaEspecialSalud;

    internal static TipoDocumento Crear(CrearTipoDocumentoCommand request)
    {
        var tipoDocumento = new TipoDocumento(
            request.Nombre,
            request.VigenciaMeses,
            request.AplicaVencimientoAutomatico,
            request.Orden,
            request.AmbitoAplicacion,
            request.Requerido,
            request.Naturaleza,
            request.Notas,
            request.Descripcion,
            request.CriteriosValidacion,
            request.SeSolicitaA,
            request.Observaciones,
            request.DeclaroOrdinario && DeclaracionOrdinariaDeAlta.Disponible
                ? SensibilidadInicial(request.Nombre, request.AmbitoAplicacion, request.Aliases,
                    [request.Descripcion, request.CriteriosValidacion, request.Notas, request.Observaciones, request.SeSolicitaA])
                : SensibilidadInicial(request.Nombre, request.AmbitoAplicacion, request.Aliases));

        if (request.DeclaroOrdinario && DeclaracionOrdinariaDeAlta.Disponible)
            tipoDocumento.RegistrarDeclaracionOrdinariaDeAlta();

        tipoDocumento.EstablecerLecturaIaActiva(false);
        tipoDocumento.EstablecerAliases(request.Aliases ?? []);

        if (request.AmbitoAplicacion == AmbitoAplicacion.Trabajador && request.TiposContratacionDeSerie is { } serie)
            tipoDocumento.EstablecerTiposContratacionDeSerie(serie);

        return tipoDocumento;
    }
}
