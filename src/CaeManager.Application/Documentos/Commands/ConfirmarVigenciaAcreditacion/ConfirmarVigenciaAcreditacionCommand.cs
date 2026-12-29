using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Commands.MarcarAcreditacionSubida;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using MediatR;

namespace CaeManager.Application.Documentos.Commands.ConfirmarVigenciaAcreditacion;

/// <summary>
/// Anota hasta cuándo vale un documento en una plataforma, sin tocar el estado
/// de la acreditación.
///
/// <para>
/// Hace falta porque confirmar la vigencia al aceptar no basta. El Gestor CAE
/// puede aceptar sin saber la fecha —«todavía no lo sé» es una respuesta
/// válida—, y sobre todo: la migración deja SIN CONFIRMAR todas las
/// acreditaciones que ya existían, incluidas las aceptadas hace meses. Sin este
/// comando ese estado sería un callejón sin salida, con la vigencia de medio
/// sistema imposible de completar desde el producto.
/// </para>
/// <para>
/// Solo sobre una acreditación Aceptada: es la única que la pantalla ofrece anotar (fila y bloque de la pestaña
/// Plataformas CAE, y «Anotar vigencia» del listado agrupado), y la precondición se comprueba aquí porque el estado
/// puede cambiar mientras el modal está abierto.
/// </para>
/// </summary>
/// <param name="VersionEsperada">
/// La de la acreditación cuando se abrió el diálogo. Si ya no es esa, la fecha se escribió mirando otra cosa: no se anota.
/// </param>
/// <param name="SoloSinConfirmar">
/// La anotación en bloque elige acreditaciones sin vigencia: si entre que se abrió el diálogo y se guarda otra persona
/// confirmó una, se conserva la suya. Anotar una sola a propósito sigue corrigiendo la que hubiera.
/// </param>
[AreaDelEncargo("Documentos")]
public record ConfirmarVigenciaAcreditacionCommand(Guid AcreditacionId, VigenciaEnPlataforma Vigencia, Guid VersionEsperada, bool SoloSinConfirmar = false) : ICommand<ResultadoAnotacionAcreditacionDto>, ICambiaEstadoDeAcreditacion;

public class ConfirmarVigenciaAcreditacionCommandHandler(
    IAcreditacionDocumentoPlataformaRepository acreditacionRepositorio, IDocumentoRepository documentoRepositorio,
    IAlcanceDatosService alcanceDatos, IProyectosQueryContext proyectosContext, ICentrosQueryContext centrosContext, IUnitOfWork unitOfWork)
    : IRequestHandler<ConfirmarVigenciaAcreditacionCommand, Result<ResultadoAnotacionAcreditacionDto>>
{
    public async Task<Result<ResultadoAnotacionAcreditacionDto>> Handle(ConfirmarVigenciaAcreditacionCommand request, CancellationToken cancellationToken)
    {
        var acreditacion = await AcreditacionSubible.CargarVisibleAsync(
            request.AcreditacionId, acreditacionRepositorio, documentoRepositorio, alcanceDatos, proyectosContext,
            centrosContext, recargar: true, cancellationToken);
        if (acreditacion is null)
            return Result.Fallo<ResultadoAnotacionAcreditacionDto>(Error.Crear("Acreditacion.NoEncontrada", "No encontramos esta acreditación."));

        if (await AcreditacionSubible.EnHistorialAsync(acreditacion, documentoRepositorio, cancellationToken) is { } fuera)
            return Result.Fallo<ResultadoAnotacionAcreditacionDto>(fuera);

        // «Esta plataforma no lo pide» entre que se abrió la pantalla y se anota: no hay vigencia que anotar.
        if (!acreditacion.PuedeConfirmarVigencia)
            return Result.Fallo<ResultadoAnotacionAcreditacionDto>(Error.Crear(
                "Acreditacion.NoRequerida", "Esta plataforma no pide este documento: no hay vigencia que anotar."));

        // Solo se anota la vigencia de lo que la plataforma ya ha validado. Si entre que se abrió la pantalla y se
        // anota alguien la rechazó o la devolvió a pendiente, la fecha describiría una acreditación que ya no existe;
        // anotarla igualmente dejaría una vigencia sobre un documento que la plataforma no da por bueno.
        if (acreditacion.Estado != EstadoAcreditacion.Aceptada)
            return Result.Fallo<ResultadoAnotacionAcreditacionDto>(Error.Crear(
                "Acreditacion.NoAceptada", "Esta acreditación ya no está validada en la plataforma: no se anota su vigencia. Recarga la pantalla."));

        if (request.SoloSinConfirmar && !acreditacion.Vigencia.EstaSinConfirmar)
            return Result.Fallo<ResultadoAnotacionAcreditacionDto>(Error.Crear(
                "Acreditacion.VigenciaYaConfirmada", "Alguien confirmó antes la vigencia de un documento de la selección: se conserva la que ya tenía. Recarga la pantalla para verla."));

        // Después de los motivos precisos: sigue aceptada, pero no es la que se vio (p. ej., se volvió a aceptar en otra Plataforma CAE).
        if (acreditacion.Version != request.VersionEsperada)
            return Result.Fallo<ResultadoAnotacionAcreditacionDto>(AcreditacionSubible.CambiadaDesdeQueSeVio);

        var estadoPrevio = acreditacion.Estado;
        var vigenciaPrevia = acreditacion.Vigencia;

        acreditacion.ConfirmarVigencia(request.Vigencia);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        // Lo que se sobrescribió y la versión resultante: es lo que necesita «Deshacer».
        return Result.Exito(new ResultadoAnotacionAcreditacionDto(acreditacion.Id, estadoPrevio, vigenciaPrevia, acreditacion.Version));
    }
}
