using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Commands.MarcarAcreditacionSubida;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Documentos.Commands.MarcarAcreditacionPendienteDeSubir;

/// <summary>
/// «Pendiente de subir» del panel «Gestionar acreditación en plataforma» (Centro 360, Cliente 360 y listas por Centro o
/// plataforma): cambia solo el estado de la acreditación en esa plataforma, nunca el Documento ni su vigencia en TALVEG.
/// Mismo alcance que <c>MarcarAcreditacionSubidaCommand</c>: la acreditación se ve si su Documento se ve, que es la
/// comprobación de cartera del Gestor CAE. Una Rechazada no vuelve a pendiente sin versión nueva (ver la entidad).
/// </summary>
[AreaDelEncargo("Documentos")]
public record MarcarAcreditacionPendienteDeSubirCommand(Guid AcreditacionId, Guid VersionEsperada) : ICommand, ICambiaEstadoDeAcreditacion;

public class MarcarAcreditacionPendienteDeSubirCommandValidator : AbstractValidator<MarcarAcreditacionPendienteDeSubirCommand>
{
    public MarcarAcreditacionPendienteDeSubirCommandValidator()
    {
        RuleFor(c => c.AcreditacionId).NotEmpty();
    }
}

public class MarcarAcreditacionPendienteDeSubirCommandHandler(
    IAcreditacionDocumentoPlataformaRepository acreditacionRepositorio, IDocumentoRepository documentoRepositorio,
    IAlcanceDatosService alcanceDatos, IProyectosQueryContext proyectosContext, ICentrosQueryContext centrosContext, IUnitOfWork unitOfWork)
    : IRequestHandler<MarcarAcreditacionPendienteDeSubirCommand, Result>
{
    public const string CodigoTransicionNoPermitida = "Acreditacion.NoVuelveAPendiente";

    public async Task<Result> Handle(MarcarAcreditacionPendienteDeSubirCommand request, CancellationToken cancellationToken)
    {
        var acreditacion = await AcreditacionSubible.CargarVisibleAsync(
            request.AcreditacionId, acreditacionRepositorio, documentoRepositorio, alcanceDatos, proyectosContext,
            centrosContext, recargar: true, cancellationToken);
        if (acreditacion is null)
            return Result.Fallo(Error.Crear("Acreditacion.NoEncontrada", "No encontramos esta acreditación."));

        // Antes del atajo de «ya está»: sobre el historial no se responde éxito.
        if (await AcreditacionSubible.EnHistorialAsync(acreditacion, documentoRepositorio, cancellationToken) is { } fuera)
            return Result.Fallo(fuera);

        if (acreditacion.Estado == EstadoAcreditacion.PendienteDeSubir)
            return Result.Exito();

        // Lo que se ve «Validada» o «Subida» en una pantalla anterior puede haberse revisado después: no se deshace a ciegas.
        if (acreditacion.Version != request.VersionEsperada)
            return Result.Fallo(AcreditacionSubible.CambiadaDesdeQueSeVio);

        if (!acreditacion.PuedeDevolverAPendienteDeSubir)
            return Result.Fallo(Error.Crear(
                CodigoTransicionNoPermitida,
                acreditacion.Estado == EstadoAcreditacion.Rechazada
                    ? "La plataforma rechazó esta versión. Sube una versión corregida del documento: al guardarla volverá a quedar pendiente de subir."
                    : "Esta plataforma no exige este documento."));

        acreditacion.DevolverAPendienteDeSubir();
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
