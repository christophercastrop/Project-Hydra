using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Blindaje42;
using CaeManager.Domain.Common;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Blindaje42.Commands.RegistrarRespuestaCertificacionTgss;

/// <summary>Registra la respuesta de la TGSS a una solicitud ya hecha — o su justificante, si llega en papel/PDF.</summary>
[AreaDelEncargo("Blindaje42")]
public record RegistrarRespuestaCertificacionTgssCommand(
    Guid SolicitudId,
    ResultadoCertificacionTgss Resultado,
    DateOnly FechaRespuesta,
    byte[]? EvidenciaContenido = null,
    string? EvidenciaNombreArchivo = null) : ICommand;

public class RegistrarRespuestaCertificacionTgssCommandValidator
    : AbstractValidator<RegistrarRespuestaCertificacionTgssCommand>
{
    public RegistrarRespuestaCertificacionTgssCommandValidator()
    {
        RuleFor(c => c.SolicitudId).NotEmpty();
        RuleFor(c => c.Resultado).IsInEnum();

        RuleFor(c => c.FechaRespuesta)
            .Must(f => f <= DiaDeNegocio.Hoy())
            .WithMessage("La fecha de respuesta no puede ser futura.");

        RuleFor(c => c.EvidenciaContenido)
            .Must(e => e is null or { Length: > 0 and <= LimitesArchivoSubido.TamanoMaximoBytes })
            .WithMessage($"La evidencia no puede estar vacía ni superar los {LimitesArchivoSubido.TamanoMaximoMb} MB.");

        RuleFor(c => c.EvidenciaNombreArchivo)
            .NotEmpty()
            .When(c => c.EvidenciaContenido is not null)
            .WithMessage("La evidencia necesita el nombre del archivo.");
    }
}

public class RegistrarRespuestaCertificacionTgssCommandHandler(
    ISolicitudCertificacionTgssRepository repositorio,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUserService,
    IFileStorageService fileStorage,
    IUnitOfWork unitOfWork)
    : IRequestHandler<RegistrarRespuestaCertificacionTgssCommand, Result>
{
    public async Task<Result> Handle(RegistrarRespuestaCertificacionTgssCommand request, CancellationToken cancellationToken)
    {
        var solicitud = await repositorio.ObtenerPorIdAsync(request.SolicitudId, cancellationToken);
        if (solicitud is null
            || !await alcanceDatos.ClienteVisibleAsync(solicitud.ClienteId, cancellationToken)
            || !await alcanceDatos.EmpresaParaGestionVisibleAsync(solicitud.EmpresaId, cancellationToken))
            return Result.Fallo(Error.Crear("CertificacionTgss.NoEncontrada", "No encontramos esta solicitud."));

        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null)
            return Result.Fallo(Error.Crear("CertificacionTgss.SinUsuario", "No pudimos identificar al usuario."));

        if (request.EvidenciaContenido is not null &&
            !ValidadorFirmaArchivo.EsDocumentoValido(request.EvidenciaContenido, request.EvidenciaNombreArchivo))
            return Result.Fallo(Error.Crear("CertificacionTgss.EvidenciaNoValida", ValidadorFirmaArchivo.MensajeDocumentoNoValido));

        if (solicitud.Resultado is null && request.FechaRespuesta < solicitud.FechaSolicitud)
            return Result.Fallo(Error.Crear("CertificacionTgss.RespuestaAnterior", "La respuesta no puede ser anterior a la solicitud."));

        try
        {
            solicitud.RegistrarRespuesta(request.Resultado, request.FechaRespuesta, usuarioId.Value);
        }
        catch (InvalidOperationException ex)
        {
            return Result.Fallo(Error.Crear("CertificacionTgss.YaRespondida", ex.Message));
        }

        if (request.EvidenciaContenido is not null)
        {
            using var contenido = new MemoryStream(request.EvidenciaContenido);
            var nombre = "evidencia" + Path.GetExtension(request.EvidenciaNombreArchivo!).ToLowerInvariant();
            var ruta = await fileStorage.GuardarAsync(contenido, nombre, cancellationToken);
            solicitud.AdjuntarEvidencia(ruta, nombre);
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
