using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plantillas;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Plantillas.Commands.CrearPlantillaDocumento;

public class CrearPlantillaDocumentoCommandHandler(
    IPlantillaDocumentoRepository documentoRepositorio,
    IPlantillaDocumentoVersionRepository versionRepositorio,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    IFileStorageService almacenamientoArchivos,
    IMedidorPaginasPdf medidorPaginas,
    IAlcanceDatosService alcanceDatos,
    IUnitOfWork unitOfWork)
    : IRequestHandler<CrearPlantillaDocumentoCommand, Result<CrearPlantillaDocumentoResultadoDto>>
{
    public async Task<Result<CrearPlantillaDocumentoResultadoDto>> Handle(
        CrearPlantillaDocumentoCommand request, CancellationToken cancellationToken)
    {
        if (request.CentroId is { } centroId)
        {
            var centrosVisibles = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
            if (centrosVisibles is not null && !centrosVisibles.Contains(centroId))
                return Result.Fallo<CrearPlantillaDocumentoResultadoDto>(Error.Crear("Plantilla.CentroSinAcceso", "No encontramos este centro."));
        }

        if (request.ClienteId is { } clienteId)
        {
            var clientesVisibles = await alcanceDatos.ObtenerClienteIdsVisiblesAsync(cancellationToken);
            if (clientesVisibles is not null && !clientesVisibles.Contains(clienteId))
                return Result.Fallo<CrearPlantillaDocumentoResultadoDto>(Error.Crear("Plantilla.ClienteSinAcceso", "No encontramos este Cliente."));
        }

        var tipoDocumento = await tiposDocumentoContext.TiposDocumento
            .FirstOrDefaultAsync(t => t.Id == request.TipoDocumentoId, cancellationToken);
        if (tipoDocumento is null)
            return Result.Fallo<CrearPlantillaDocumentoResultadoDto>(Error.Crear("Plantilla.TipoDocumentoNoEncontrado", "No encontramos este tipo de documento."));
        if (tipoDocumento.AmbitoAplicacion != request.AmbitoAplicacion)
            return Result.Fallo<CrearPlantillaDocumentoResultadoDto>(Error.Crear(
                "Plantilla.AmbitoIncorrecto",
                $"\"{tipoDocumento.Nombre}\" es un tipo de documento de otro ámbito — no coincide con el ámbito elegido para esta plantilla."));

        if (!ValidadorFirmaArchivo.EsDocumentoValido(request.Contenido, request.NombreArchivo)
            || !string.Equals(Path.GetExtension(request.NombreArchivo), ".pdf", StringComparison.OrdinalIgnoreCase))
            return Result.Fallo<CrearPlantillaDocumentoResultadoDto>(Error.Crear("Plantilla.ArchivoNoValido", ValidadorFirmaArchivo.MensajePlantillaNoValida));

        // Antes de guardar: un PDF que no se puede abrir dejaría una plantilla que no se puede configurar ni usar.
        var paginas = await medidorPaginas.MedirAsync(request.Contenido, cancellationToken);
        if (paginas.EsFallido)
            return Result.Fallo<CrearPlantillaDocumentoResultadoDto>(paginas.Error);

        var hash = CalcularHash(request.Contenido);

        using var flujo = new MemoryStream(request.Contenido);
        var archivoUrl = await almacenamientoArchivos.GuardarAsync(flujo, "plantilla.pdf", cancellationToken);

        var documento = new PlantillaDocumento(
            OrigenPlantilla.Externa, request.Nombre, request.AmbitoAplicacion, request.FormatoOrigen, request.TipoDocumentoId,
            request.Descripcion, request.CentroId, request.ClienteId);
        documentoRepositorio.Agregar(documento);

        var version = new PlantillaDocumentoVersion(documento.Id, numeroVersion: 1, archivoUrl, hash);
        versionRepositorio.Agregar(version);

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito(new CrearPlantillaDocumentoResultadoDto(documento.Id, version.Id));
    }

    private static string CalcularHash(byte[] contenido) => Convert.ToHexStringLower(SHA256.HashData(contenido));
}
