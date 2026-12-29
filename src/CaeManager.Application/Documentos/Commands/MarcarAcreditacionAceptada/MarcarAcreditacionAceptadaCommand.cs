using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Commands.MarcarAcreditacionSubida;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using MediatR;

namespace CaeManager.Application.Documentos.Commands.MarcarAcreditacionAceptada;

/// <summary>
/// "Marcar validado" del drill-down por plataforma — ver
/// MarcarAcreditacionSubidaCommand, mismo motivo, misma forma.
///
/// <para>
/// Lleva la vigencia porque aceptar es el momento en que el Gestor CAE la sabe:
/// acaba de mirar la plataforma. El tipo <see cref="VigenciaEnPlataforma"/> no
/// admite una combinación incoherente, así que el handler no tiene nada que
/// validar aquí; si el Gestor no la sabe, viaja SinConfirmar, que es un dato y
/// no un hueco.
/// </para>
/// </summary>
[AreaDelEncargo("Documentos")]
public record MarcarAcreditacionAceptadaCommand(Guid AcreditacionId, VigenciaEnPlataforma Vigencia, Guid VersionEsperada) : ICommand<ResultadoAnotacionAcreditacionDto>, ICambiaEstadoDeAcreditacion;

public class MarcarAcreditacionAceptadaCommandHandler(
    IAcreditacionDocumentoPlataformaRepository acreditacionRepositorio, IDocumentoRepository documentoRepositorio,
    IAlcanceDatosService alcanceDatos, IProyectosQueryContext proyectosContext, ICentrosQueryContext centrosContext, IUnitOfWork unitOfWork)
    : IRequestHandler<MarcarAcreditacionAceptadaCommand, Result<ResultadoAnotacionAcreditacionDto>>
{
    public async Task<Result<ResultadoAnotacionAcreditacionDto>> Handle(MarcarAcreditacionAceptadaCommand request, CancellationToken cancellationToken)
    {
        var acreditacion = await AcreditacionSubible.CargarVisibleAsync(
            request.AcreditacionId, acreditacionRepositorio, documentoRepositorio, alcanceDatos, proyectosContext,
            centrosContext, recargar: true, cancellationToken);
        if (acreditacion is null)
            return Result.Fallo<ResultadoAnotacionAcreditacionDto>(Error.Crear("Acreditacion.NoEncontrada", "No encontramos esta acreditación."));

        if (await AcreditacionSubible.EnHistorialAsync(acreditacion, documentoRepositorio, cancellationToken) is { } fuera)
            return Result.Fallo<ResultadoAnotacionAcreditacionDto>(fuera);

        if (acreditacion.Version != request.VersionEsperada)
            return Result.Fallo<ResultadoAnotacionAcreditacionDto>(AcreditacionSubible.CambiadaDesdeQueSeVio);

        var estadoPrevio = acreditacion.Estado;
        var vigenciaPrevia = acreditacion.Vigencia;

        acreditacion.MarcarAceptada(request.Vigencia);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        // Lo que se sobrescribió y la versión resultante: es lo que necesita «Deshacer».
        return Result.Exito(new ResultadoAnotacionAcreditacionDto(acreditacion.Id, estadoPrevio, vigenciaPrevia, acreditacion.Version));
    }
}
