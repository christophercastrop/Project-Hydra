using CaeManager.Application.Common;
using Amazon;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Infrastructure.DataProtection;

/// <summary>
/// Comprueba al arrancar que el bucket de <c>DataProtection:S3</c> configurado
/// existe, es accesible y permite escribir, consultar los metadatos y borrar
/// un objeto testigo con clave propia de cada ejecución, incluso cuando varias
/// réplicas comparten prefijo. Igual que en <c>VerificacionKmsHostedService</c>,
/// la comprobación detecta credenciales IAM incorrectas antes de que una réplica
/// necesite descifrar datos que cifró otra.
/// </summary>
public class VerificacionDataProtectionS3HostedService(
    IOptions<DataProtectionS3Options> opciones,
    ILogger<VerificacionDataProtectionS3HostedService> logger) : IHostedService
{
    private const string NombreTestigo = "_verificacion-dataprotection-s3-caemanager";
    private readonly Func<DataProtectionS3Options, IAmazonS3> _crearClienteS3 = config => new AmazonS3Client(
        config.AccessKeyId, config.SecretAccessKey, RegionEndpoint.GetBySystemName(config.Region));

    internal VerificacionDataProtectionS3HostedService(
        IOptions<DataProtectionS3Options> opciones,
        ILogger<VerificacionDataProtectionS3HostedService> logger,
        Func<DataProtectionS3Options, IAmazonS3> crearClienteS3) : this(opciones, logger)
    {
        _crearClienteS3 = crearClienteS3;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // P41c: todo lo que haga este servicio de fondo lo hace la propia
        // plataforma, y la auditoría lo conserva como tal. Se declara aquí, en el
        // punto de entrada, y no alrededor de cada guardado: así ningún camino
        // interno —ni uno añadido después— se queda fuera por olvido.
        using var ambitoActor = AmbitoActorAuditoria.EstablecerSistema();

        var config = opciones.Value;
        using var cliente = _crearClienteS3(config);
        var clave = $"{config.Prefijo}{NombreTestigo}-{Guid.NewGuid():N}";

        try
        {
            await cliente.PutObjectAsync(new PutObjectRequest
            {
                BucketName = config.BucketName,
                Key = clave,
                ContentBody = DateTime.UtcNow.ToString("O"),
            }, cancellationToken);

            await cliente.GetObjectMetadataAsync(config.BucketName, clave, cancellationToken);
            await cliente.DeleteObjectAsync(config.BucketName, clave, cancellationToken);

            logger.LogInformation(
                "Llavero de Data Protection: S3 operativo (bucket {Bucket}, región {Region}, prefijo {Prefijo}). " +
                "Todas las réplicas comparten el mismo juego de claves.",
                config.BucketName, config.Region, config.Prefijo);
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Llavero de Data Protection: DataProtection:S3 está activado pero el bucket {Bucket} no " +
                "respondió al put/get/delete de prueba. Revisa AccessKeyId/SecretAccessKey/BucketName/Region " +
                "y los permisos IAM — mientras tanto, las claves siguen leyéndose/escribiéndose ahí igual, " +
                "así que cualquier fallo real de acceso solo aparecerá al generar o leer una clave.",
                config.BucketName);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
