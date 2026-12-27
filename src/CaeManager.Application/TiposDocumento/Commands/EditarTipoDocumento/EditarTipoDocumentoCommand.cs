using System.Resources;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Acreditacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Trabajadores;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.TiposDocumento.Commands.EditarTipoDocumento;

[AreaDelEncargo("TiposDocumento")]
public record EditarTipoDocumentoCommand(
    Guid Id,
    string Nombre,
    int? VigenciaMeses,
    bool AplicaVencimientoAutomatico,
    int Orden,
    RequisitoDocumental Requerido,
    NaturalezaJuridica Naturaleza,
    string? Notas,
    string? Descripcion,
    string? CriteriosValidacion,
    string? SeSolicitaA,
    string? Observaciones,
    IReadOnlyList<Guid> CentroIds,
    IReadOnlyList<string>? Aliases = null,
    // Serie por tipo de contratación (solo Ámbito Trabajador). Null = se conserva la que tenga.
    TiposContratacion? TiposContratacionDeSerie = null,
    // Sin selección inicial solo se pueden indicar altas.
    IReadOnlyList<Guid>? CentroIdsOriginales = null) : ICommand;

public class EditarTipoDocumentoCommandValidator : AbstractValidator<EditarTipoDocumentoCommand>
{
    public EditarTipoDocumentoCommandValidator()
    {
        RuleFor(c => c.Id).NotEmpty();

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
        RuleFor(c => c.Observaciones).MaximumLength(TipoDocumento.LongitudMaximaObservaciones);

        RuleFor(c => c.TiposContratacionDeSerie)
            .Must(t => t is null || (t.Value & TiposContratacion.Todos) != TiposContratacion.Ninguno)
            .WithMessage("Marca al menos un tipo de contratación al que se pide de serie este documento.");
    }
}

public class EditarTipoDocumentoCommandHandler(
    ITipoDocumentoRepository repositorio, ITipoDocumentoCentroRepository tipoDocumentoCentroRepositorio,
    ICentrosQueryContext centrosContext, IAltaAcreditacionesPlataformaService altaAcreditaciones,
    IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork,
    ISerializacionAltasAcreditacionEmpresa serializacionAltas, ICurrentUserService currentUserService,
    // Opcional solo mientras la PR #2104 cambia los tests que construyen este handler: el contenedor siempre lo resuelve
    // (InvalidadorAlcanceInerte por defecto, el AlcanceDatosService del circuito en la Web). Issue #2118.
    IInvalidadorAlcance? invalidadorAlcance = null)
    : IRequestHandler<EditarTipoDocumentoCommand, Result>
{
    // Application no puede referenciar Infrastructure.Identity.Roles — mismo motivo que en AutorizacionEscrituraBehavior.
    private const string RolAdministrador = "Administrador";

    private static readonly Error SoloAdministrador =
        Error.Crear("TipoDocumento.SoloAdministrador", "Solo un Administrador puede editar tipos de documento.");

    private static readonly ResourceManager Textos = new(
        "CaeManager.Application.TiposDocumento.Recursos.ErroresTipoDocumento", typeof(EditarTipoDocumentoCommandHandler).Assembly);

    /// <summary>
    /// La edición puede empezar a exigir el tipo (de serie o en Centros nuevos), así que se serializa con el alta de un
    /// Documento de Empresa (ver <see cref="ISerializacionAltasAcreditacionEmpresa"/>): sin ello, el Documento lee el
    /// requisito antiguo, la edición no ve el Documento y el par se pierde (revisión Codex de la PR #2074, ronda 3,
    /// hallazgo 2). Saber si la empieza a exigir pide leer el tipo y sus filas, así que se serializa siempre y todo se
    /// lee dentro: un reintento empieza con el contexto vacío. También la Asignación de Cartera, sin el alcance memoizado
    /// antes de esperar el candado, igual que en BloqueoRespuestaSugerida.ComprobarEnvioPorBuzonAsync (issue #2118).
    /// </summary>
    public async Task<Result> Handle(EditarTipoDocumentoCommand request, CancellationToken cancellationToken)
    {
        if (await currentUserService.ObtenerRolEfectivoAsync() != RolAdministrador)
            return Result.Fallo(SoloAdministrador);

        return await serializacionAltas.EjecutarAsync(async ct =>
        {
            invalidadorAlcance?.Invalidar();
            // Otra vez bajo el candado: la Asignación de Operación de la que sale el rol pudo revocarse mientras se esperaba.
            return await currentUserService.ObtenerRolEfectivoAsync() == RolAdministrador
                ? await EditarAsync(request, ct)
                : Result.Fallo(SoloAdministrador);
        }, cancellationToken);
    }

    /// <summary>
    /// ¿Escribe <paramref name="texto"/> un indicio médico que su campo no tenía? El mismo texto, aunque cambien las
    /// mayúsculas, no introduce nada si ya lo daba; si al cambiarlas empieza a darlo («INFORMEVIH» a «InformeVIH»), sí.
    /// </summary>
    private static bool IntroduceIndicio(string texto, IEnumerable<string> anteriores) =>
        IndiciosDeDatoDeSalud.Hay(texto)
        && !anteriores.Any(a => string.Equals(a, texto.Trim(), StringComparison.OrdinalIgnoreCase) && IndiciosDeDatoDeSalud.Hay(a));

    /// <summary>A quién se pide el tipo en un Centro sin fila propia.</summary>
    private static TiposContratacion ExigidoPorDefecto(TipoDocumento tipo) =>
        tipo.Requerido == RequisitoDocumental.Si ? tipo.TiposContratacionDeSerie : TiposContratacion.Ninguno;

    private async Task<Result> EditarAsync(EditarTipoDocumentoCommand request, CancellationToken cancellationToken)
    {
        // Bajo el candado, lo confirmado en la base: el contexto (uno por circuito) puede rastrear el tipo y sus filas
        // de antes de esperar, con un Requerido o un Incluido viejos. Con ellos, el comando no vería que empieza a
        // exigir el tipo, y volver a pedir lo que otra edición acababa de quitar no sería un cambio para EF (revisión
        // Codex de la PR #2074, ronda 4, hallazgos 1 y 2).
        var tipoDocumento = await repositorio.ObtenerPorIdActualizadoAsync(request.Id, cancellationToken);
        if (tipoDocumento is null)
            return Result.Fallo(Error.Crear("TipoDocumento.NoEncontrado", "No encontramos este tipo de documento."));

        // Un catálogo de antes puede tener dos que solo cambian en las mayúsculas: se editan sin tocar el nombre.
        if (request.Nombre?.Trim() != tipoDocumento.Nombre && await repositorio.ExisteConNombreAsync(request.Nombre, request.Id, cancellationToken))
            return Result.Fallo(Error.Crear("TipoDocumento.NombreDuplicado", "Ya existe un tipo de documento con este nombre."));

        // Un tipo archivado no se pide: ni de serie (TipoDocumento.Actualizar lo impide) ni en Centros nuevos (mismo
        // criterio que EstablecerDocumentacionRequeridaCentroCommand). Se rechaza aquí como Result, antes de mutar nada.
        if (tipoDocumento.Archivado && request.Requerido != RequisitoDocumental.No)
            return Result.Fallo(Error.Crear("TipoDocumento.Archivado", "Este tipo de documento está archivado y no se pide de serie; pide su sustituto."));

        var exigidoDeSerieAntes = tipoDocumento.Requerido == RequisitoDocumental.Si;
        var exigidoPorDefectoAntes = ExigidoPorDefecto(tipoDocumento);

        // Solo se mira lo que esta edición escribe de nuevo: guardar otro campo no reclasifica un tipo existente. Y solo
        // protege: renombrarlo o quitarle el alias después no le retira la protección. Cada campo se compara con lo que él
        // mismo decía: pasar un alias antiguo a nombre, o al revés, es escribirlo de nuevo.
        var aliasAnteriores = tipoDocumento.Aliases.Select(a => a.Texto).ToList();
        if (IntroduceIndicio(request.Nombre, [tipoDocumento.Nombre])
            || (request.Aliases ?? []).Any(alias => IntroduceIndicio(alias, aliasAnteriores)))
            tipoDocumento.ProtegerComoDatoDeSalud();

        tipoDocumento.Actualizar(
            request.Nombre,
            request.VigenciaMeses,
            request.AplicaVencimientoAutomatico,
            request.Orden,
            request.Requerido,
            request.Naturaleza,
            request.Notas,
            request.Descripcion,
            request.CriteriosValidacion,
            request.SeSolicitaA,
            request.Observaciones);

        tipoDocumento.EstablecerAliases(request.Aliases ?? []);

        // Restringir la serie no da de baja nada: los Documentos ya creados siguen ahí y solo dejan de exigirse
        // de serie a quien queda fuera. Ampliarla no crea pendientes de acreditar (ver IAltaAcreditacionesPlataformaService);
        // pasar Requerido a Sí sí los crea, abajo, pero solo de Documentos de Empresa, que no tienen serie.
        if (tipoDocumento.AmbitoAplicacion == AmbitoAplicacion.Trabajador && request.TiposContratacionDeSerie is { } serie)
            tipoDocumento.EstablecerTiposContratacionDeSerie(serie);

        // Se aplican solo los cambios de selección desde que se abrió la edición. Para el resto
        // de Centros manda lo que se relee bajo el candado. Desmarcar retira solo una inclusión
        // vigente. Marcar un Centro excluido convierte su fila y conserva sus ajustes (§ 0.4).
        var todasLasFilas = await tipoDocumentoCentroRepositorio.ObtenerPorTipoDocumentoActualizadoAsync(tipoDocumento.Id, cancellationToken);
        var actuales = todasLasFilas.Where(tc => tc.Incluido).ToList();
        var originales = (request.CentroIdsOriginales ?? []).ToHashSet();
        var deseados = request.CentroIds.ToHashSet();
        var actualesCentroIds = actuales.Select(tc => tc.CentroId).ToHashSet();

        // Un Centro que esta edición conserva marcado puede haber perdido su fila mientras tanto: ahora sigue el valor por
        // defecto. Si esta misma edición lo cambia, en ese Centro se pediría algo que ninguna de las dos personas confirmó.
        // Con una exclusión expresa no ocurre: esa fila manda sobre el valor por defecto.
        if (ExigidoPorDefecto(tipoDocumento) != exigidoPorDefectoAntes
            && originales.Intersect(deseados).Except(todasLasFilas.Select(tc => tc.CentroId)).Any())
            return Result.Fallo(Error.Crear("TipoDocumento.CentrosCambiados", Textos.GetString("CentrosCambiados")!));

        // Verificación de Ids ajenos — ver P0-1 de Project-Hydra-Negocio/MATURITY_REVIEW.md
        // (hallazgo de la auditoría de PR #48). Solo hace falta verificar las
        // vinculaciones NUEVAS: las que ya estaban antes ya pasaron por esta
        // comprobación cuando se crearon.
        //
        // Asignación de Cartera: las vinculaciones nuevas tienen que caer en la cartera de gestión
        // (mismo criterio que EstablecerDocumentacionRequeridaCentroCommand), y las bajas por ausencia
        // solo se calculan sobre los Centros que la cartera deja gestionar: un Centro que el usuario no
        // podía desmarcar no se interpreta como quitado.
        var centrosDeGestion = await alcanceDatos.ObtenerCentroIdsParaGestionAsync(cancellationToken);
        var centroIdsNuevos = deseados.Except(originales).Except(actualesCentroIds).ToList();
        if (tipoDocumento.Archivado && centroIdsNuevos.Count > 0)
            return Result.Fallo(Error.Crear("TipoDocumento.Archivado", "Este tipo de documento está archivado; exige su sustituto en los Centros."));
        if (await centrosContext.Centros.Where(c => centroIdsNuevos.Contains(c.Id)).CountAsync(cancellationToken) != centroIdsNuevos.Count
            || (centrosDeGestion is not null && !centroIdsNuevos.All(centrosDeGestion.Contains)))
            return Result.Fallo(Error.Crear("TipoDocumento.CentroNoEncontrado", "Alguno de los centros seleccionados no existe."));

        foreach (var tc in actuales.Where(tc => originales.Contains(tc.CentroId) && !deseados.Contains(tc.CentroId)
                                                && (centrosDeGestion is null || centrosDeGestion.Contains(tc.CentroId))))
            tipoDocumentoCentroRepositorio.Eliminar(tc);

        var filaExcluidaPorCentroId = todasLasFilas.Where(tc => !tc.Incluido).ToDictionary(tc => tc.CentroId);
        var requisitosNuevos = new List<TipoDocumentoCentro>();
        foreach (var centroId in centroIdsNuevos)
        {
            if (filaExcluidaPorCentroId.TryGetValue(centroId, out var filaExcluida))
            {
                filaExcluida.Actualizar(true, filaExcluida.PeriodicidadEspecialMeses, filaExcluida.BloqueaAcceso, filaExcluida.ArchivoUrl, filaExcluida.NombreArchivoOriginal, filaExcluida.ToleranciaDias);
                requisitosNuevos.Add(filaExcluida);
            }
            else
            {
                var fila = new TipoDocumentoCentro(tipoDocumento.Id, centroId);
                tipoDocumentoCentroRepositorio.Agregar(fila);
                requisitosNuevos.Add(fila);
            }
        }

        // Los Centros que pasan a exigir el tipo: los Documentos de ese tipo de
        // quienes ya tienen actividad en ellos nacen pendientes de acreditar (misma regla
        // que EstablecerDocumentacionRequeridaCentroCommand). Si el valor general de
        // Requerido pasa a Sí, cada Centro con acceso de plataforma que no tiene fila
        // propia pasa a exigirlo (la fila, si existe, sigue mandando), y por esa vía solo
        // se acreditan los Documentos de Empresa: los de Trabajador siguen como antes de
        // la regla A-1, sin propagación del valor general (decisión del propietario del
        // producto del 2026-11-08, revisión Codex de la PR #2074, ronda 5). Bajar
        // Requerido no da de baja nada: ver IAltaAcreditacionesPlataformaService.
        var pasaAExigirseDeSerie = !exigidoDeSerieAntes && tipoDocumento.Requerido == RequisitoDocumental.Si;
        await altaAcreditaciones.AgregarPendientesAsync(new AltasConAcreditacion
        {
            Requisitos = requisitosNuevos,
            TiposQuePasanAExigirseDeSerie = pasaAExigirseDeSerie ? [tipoDocumento.Id] : [],
        }, cancellationToken);

        // Y después de todas las consultas: pudo revocarse durante ellas. El fallo deshace la transacción y vacía el contexto
        // (ITransaccionDeComando), así que nada de lo cambiado arriba queda para otro guardado.
        invalidadorAlcance?.Invalidar();
        if (await currentUserService.ObtenerRolEfectivoAsync() != RolAdministrador)
            return Result.Fallo(SoloAdministrador);

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
