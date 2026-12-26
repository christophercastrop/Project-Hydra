using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Subcontratas;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Subcontratas.Commands.RegistrarVerificacionExterna;

/// <summary>
/// Registra una comprobación manual del cumplimiento de una Subcontrata en la
/// plataforma del titular de un Centro (ADR-005 § 2.3). Siempre crea un
/// registro nuevo; corregir uno ya registrado es otra orden
/// (<c>ActualizarVerificacionExternaSubcontrataCommand</c>). El semáforo lo deriva la consulta de
/// supervisión de la última no eliminada.
/// </summary>
[AreaDelEncargo("Subcontratas")]
public record RegistrarVerificacionExternaSubcontrataCommand(
    Guid SubcontrataId,
    Guid CentroId,
    Guid TipoDocumentoId,
    DateOnly FechaVerificacion,
    ResultadoVerificacionExterna Resultado,
    DateOnly? ValidoHasta,
    string? Observaciones,
    byte[]? EvidenciaContenido = null,
    string? EvidenciaNombreArchivo = null) : ICommand;

public class RegistrarVerificacionExternaSubcontrataCommandValidator
    : AbstractValidator<RegistrarVerificacionExternaSubcontrataCommand>
{
    public RegistrarVerificacionExternaSubcontrataCommandValidator()
    {
        RuleFor(c => c.SubcontrataId).NotEmpty();
        RuleFor(c => c.CentroId).NotEmpty();
        RuleFor(c => c.TipoDocumentoId).NotEmpty();
        RuleFor(c => c.Resultado).IsInEnum();

        RuleFor(c => c.FechaVerificacion)
            .Must(f => f <= DiaDeNegocio.Hoy())
            .WithMessage("La fecha de verificación no puede ser futura.");

        RuleFor(c => c.Observaciones)
            .MaximumLength(VerificacionExternaSubcontrata.LongitudMaximaObservaciones)
            .WithMessage($"Las observaciones no pueden superar {VerificacionExternaSubcontrata.LongitudMaximaObservaciones} caracteres.");

        RuleFor(c => c.EvidenciaContenido)
            .Must(e => e is null or { Length: > 0 and <= LimitesArchivoSubido.TamanoMaximoBytes })
            .WithMessage($"La evidencia no puede estar vacía ni superar los {LimitesArchivoSubido.TamanoMaximoMb} MB.");

        RuleFor(c => c.EvidenciaNombreArchivo)
            .NotEmpty()
            .When(c => c.EvidenciaContenido is not null)
            .WithMessage("La evidencia necesita el nombre del archivo.");
    }
}

public class RegistrarVerificacionExternaSubcontrataCommandHandler(
    IEmpresaRepository subcontrataRepositorio,
    IVerificacionExternaSubcontrataRepository verificacionRepositorio,
    ICentrosQueryContext centrosContext,
    IEmpresasQueryContext empresasContext,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUserService,
    GuardadoConApunte guardado,
    IUnitOfWork unitOfWork)
    : IRequestHandler<RegistrarVerificacionExternaSubcontrataCommand, Result>
{
    public async Task<Result> Handle(
        RegistrarVerificacionExternaSubcontrataCommand request, CancellationToken cancellationToken)
    {
        var subcontrata = await subcontrataRepositorio.ObtenerPorIdAsync(request.SubcontrataId, cancellationToken);
        if (subcontrata is null || !await alcanceDatos.SubcontrataParaGestionVisibleAsync(subcontrata.Id, cancellationToken))
            return Result.Fallo(Error.Crear("Subcontrata.NoEncontrada", "No encontramos esta subcontrata."));

        // Ids ajenos bajo el filtro de tenant = no encontrados (regla global del repo).
        // Mismo criterio que CentrosSeleccionables de ObtenerSupervisionSubcontrataQuery, en sus dos
        // mitades. Pertenencia: el Centro tiene que estar bajo un Cliente con una RelacionEmpresarial
        // vigente con ESTA Subcontrata — si no, es un Centro ajeno aunque exista en el tenant.
        // Alcance: además tiene que estar al alcance de gestión de quien registra. Gestionar la
        // Subcontrata no basta: bajo una Asignación de Operación acotada a un Cliente empresarial se
        // gestiona la Subcontrata sin gestionar los Centros de otro Cliente empresarial al que también sirve.
        // Las dos negativas responden igual, y antes que la comprobación de gestión CAE de abajo: un
        // Centro fuera de alcance no se distingue de uno que no existe.
        var centroEnRelacionVigente = await empresasContext.RelacionesEmpresariales
            .Where(r => r.ProveedoraId == request.SubcontrataId && r.VigenciaHasta == null)
            .Join(centrosContext.Centros, r => r.ClienteId, c => c.ClienteId, (r, c) => c.Id)
            .AnyAsync(id => id == request.CentroId, cancellationToken);
        if (!centroEnRelacionVigente || !await alcanceDatos.CentroParaGestionVisibleAsync(request.CentroId, cancellationToken))
            return Result.Fallo(Error.Crear("VerificacionExterna.CentroNoEncontrado", "No encontramos este centro."));

        // P1-X2: un Centro sin gestión CAE no acredita nada ante nadie; sus
        // verificaciones anteriores se conservan, pero no se registran nuevas.
        if ((await CentrosSinGestionCae.FiltrarAsync(centrosContext, [request.CentroId], cancellationToken)).Count > 0)
            return Result.Fallo(Error.Crear(
                "VerificacionExterna.CentroSinGestionCae", "Este centro no requiere gestión CAE: no hay nada que verificar."));

        // Mismo criterio que _tiposVerificables del drawer y que tiposCandidatos de
        // ObtenerSupervisionSubcontrataQuery: los ámbitos que un portal puede exigir a
        // una subcontrata. No se exige que el tipo esté "aplicado" en este Centro
        // concreto (ResolucionTipoDocumentoCentro.Aplica) — la propia consulta de
        // supervisión muestra y conserva verificaciones sobre tipos no exigidos
        // (evidencia voluntaria), así que ese cruce es intencional, no un hueco.
        if (!await tiposDocumentoContext.TiposDocumento.AnyAsync(
                t => t.Id == request.TipoDocumentoId &&
                     (t.AmbitoAplicacion == AmbitoAplicacion.Trabajador || t.AmbitoAplicacion == AmbitoAplicacion.Empresa),
                cancellationToken))
            return Result.Fallo(Error.Crear("VerificacionExterna.TipoNoEncontrado", "No encontramos este tipo de documento."));

        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null)
            return Result.Fallo(Error.Crear("VerificacionExterna.SinUsuario", "No pudimos identificar al usuario verificador."));

        if (request.EvidenciaContenido is not null)
        {
            var validacion = ValidacionEvidenciaVerificacionExterna.Validar(request.EvidenciaContenido, request.EvidenciaNombreArchivo);
            if (validacion.EsFallido)
                return validacion;
        }

        var verificacion = new VerificacionExternaSubcontrata(
            request.SubcontrataId,
            request.CentroId,
            request.TipoDocumentoId,
            request.FechaVerificacion,
            request.Resultado,
            usuarioId.Value,
            request.ValidoHasta,
            request.Observaciones);

        if (request.EvidenciaContenido is not null)
        {
            using var contenido = new MemoryStream(request.EvidenciaContenido);
            var ruta = await guardado.GuardarAsync(contenido, request.EvidenciaNombreArchivo!, cancellationToken);
            verificacion.AdjuntarEvidencia(ruta, request.EvidenciaNombreArchivo!);
        }

        verificacionRepositorio.Agregar(verificacion);

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
