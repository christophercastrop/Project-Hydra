using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plantillas;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Plantillas.Commands.AgregarVersionPlantilla;

public class AgregarVersionPlantillaCommandHandler(
    IPlantillaDocumentoRepository plantillaRepositorio,
    IPlantillaDocumentoVersionRepository versionRepositorio,
    GuardadoConApunte guardado,
    IMedidorPaginasPdf medidorPaginas,
    IAlcanceDatosService alcanceDatos,
    IUnitOfWork unitOfWork)
    : IRequestHandler<AgregarVersionPlantillaCommand, Result<AgregarVersionPlantillaResultadoDto>>
{
    public async Task<Result<AgregarVersionPlantillaResultadoDto>> Handle(
        AgregarVersionPlantillaCommand request, CancellationToken cancellationToken)
    {
        // Asignación de Cartera: una plantilla atada a un Centro o a un Cliente empresarial fuera del
        // alcance responde igual que una que no existe (ver AlcanceDePlantillas).
        var plantilla = await plantillaRepositorio.ObtenerPorIdAsync(request.PlantillaDocumentoId, cancellationToken);
        if (plantilla is null || !await alcanceDatos.PlantillaDentroDeAlcanceAsync(plantilla, cancellationToken))
            return Result.Fallo<AgregarVersionPlantillaResultadoDto>(Error.Crear("Plantilla.NoEncontrada", "No encontramos esta plantilla."));

        if (!ValidadorFirmaArchivo.EsDocumentoValido(request.Contenido, request.NombreArchivo)
            || !string.Equals(Path.GetExtension(request.NombreArchivo), ".pdf", StringComparison.OrdinalIgnoreCase))
            return Result.Fallo<AgregarVersionPlantillaResultadoDto>(Error.Crear("Plantilla.ArchivoNoValido", ValidadorFirmaArchivo.MensajePlantillaNoValida));

        // Antes de guardar: un PDF que no se puede abrir dejaría una plantilla que no se puede configurar ni usar.
        var paginas = await medidorPaginas.MedirAsync(request.Contenido, cancellationToken);
        request.ReservaEntrada?.Dispose();
        if (paginas.EsFallido)
            return Result.Fallo<AgregarVersionPlantillaResultadoDto>(paginas.Error);

        var todasLasVersiones = await versionRepositorio.ObtenerPorPlantillaAsync(plantilla.Id, cancellationToken);
        var siguienteNumeroVersion = (todasLasVersiones.Count == 0 ? 0 : todasLasVersiones.Max(v => v.NumeroVersion)) + 1;

        var versionActual = plantilla.VersionActualId is { } versionActualId
            ? todasLasVersiones.FirstOrDefault(v => v.Id == versionActualId)
            : null;

        var hash = CalcularHash(request.Contenido);
        var archivoIdentico = versionActual?.HashSha256ArchivoOriginal == hash;

        using var flujo = new MemoryStream(request.Contenido);
        var archivoUrl = await guardado.GuardarAsync(flujo, "plantilla.pdf", cancellationToken);

        var nuevaVersion = new PlantillaDocumentoVersion(plantilla.Id, siguienteNumeroVersion, archivoUrl, hash);

        if (versionActual is not null && versionActual.Elementos.Count > 0)
        {
            var elementosCopiados = versionActual.Elementos.Select(e => new PlantillaElemento(
                nuevaVersion.Id, e.Tipo, e.Pagina, e.X, e.Y, e.Ancho, e.Alto, e.EtiquetaVisible,
                e.FuenteDato, e.ValorConstante, e.Formato, e.Obligatorio, e.RolFirmante, e.NombreCampoAcroForm));
            nuevaVersion.EstablecerElementos(elementosCopiados);
            nuevaVersion.MarcarPendienteRevision();
        }

        versionRepositorio.Agregar(nuevaVersion);

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex is not DbUpdateConcurrencyException)
        {
            // Auditoría de seguridad del módulo (2026-08-30), pendiente 3.5:
            // dos altas de versión concurrentes sobre la MISMA plantilla
            // pueden calcular el mismo siguienteNumeroVersion (MAX+1 leído
            // antes de guardar) — la restricción única de BD
            // (TenantId, PlantillaDocumentoId, NumeroVersion) impide que las
            // dos lleguen a persistirse, pero antes esa excepción llegaba sin
            // traducir al llamador. No es DbUpdateConcurrencyException
            // (ningún token optimista chocó, son dos inserts nuevos) así que
            // ConcurrenciaBehavior no la ve.
            // El archivo no se borra: un reintento de la conexión puede chocar con la versión que él mismo ya había
            // confirmado, y entonces es el suyo. Su clave está apuntada (GuardadoConApunte).
            return Result.Fallo<AgregarVersionPlantillaResultadoDto>(Error.Crear(
                "Plantilla.VersionEnConflicto",
                "Otra persona guardó una versión de esta plantilla al mismo tiempo. Vuelve a intentarlo."));
        }

        return Result.Exito(new AgregarVersionPlantillaResultadoDto(nuevaVersion.Id, archivoIdentico));
    }

    private static string CalcularHash(byte[] contenido) => Convert.ToHexStringLower(SHA256.HashData(contenido));
}
