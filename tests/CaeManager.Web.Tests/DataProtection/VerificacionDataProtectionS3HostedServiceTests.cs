using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using CaeManager.Infrastructure.DataProtection;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Web.Tests.DataProtection;

public class VerificacionDataProtectionS3HostedServiceTests
{
    private const string Bucket = "bucket-pruebas";
    private const string Prefijo = "claves-dp/";
    private const string Region = "eu-west-1";
    private static readonly (string Bucket, string Clave) ObjetoAjeno = (Bucket, Prefijo + "key-1.xml");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Arranques_solapados_con_el_mismo_prefijo_verifican_y_borran_su_propio_testigo(bool mismaInstancia)
    {
        var liberarPrimeraEscritura = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var s3 = new S3Falso(liberarPrimeraEscritura.Task);
        var primeraSonda = CrearSonda(s3);
        var segundaSonda = mismaInstancia ? primeraSonda : CrearSonda(s3);

        // S3 ya tiene el primer testigo cuando arranca la segunda sonda.
        var primerArranque = primeraSonda.StartAsync(CancellationToken.None);
        try
        {
            await segundaSonda.StartAsync(CancellationToken.None);
        }
        finally
        {
            liberarPrimeraEscritura.SetResult();
            await primerArranque;
        }

        var primeraClave = s3.Operaciones[0].Clave;
        var segundaClave = s3.Operaciones[1].Clave;
        Assert.Equal(new[]
        {
            ("put", Bucket, primeraClave),
            ("put", Bucket, segundaClave),
            ("metadatos", Bucket, segundaClave),
            ("delete", Bucket, segundaClave),
            ("metadatos", Bucket, primeraClave),
            ("delete", Bucket, primeraClave)
        }, s3.Operaciones);
        Assert.NotEqual(primeraClave, segundaClave);
        Assert.Equal(ObjetoAjeno, Assert.Single(s3.Objetos));
    }

    [Fact]
    public async Task Un_arranque_verifica_y_borra_solo_el_testigo_que_escribio()
    {
        var s3 = new S3Falso();
        using var cancelacion = new CancellationTokenSource();

        await CrearSonda(s3).StartAsync(cancelacion.Token);

        var clave = s3.Operaciones[0].Clave;
        Assert.StartsWith(Prefijo, clave);
        Assert.Equal(new[]
        {
            ("put", Bucket, clave),
            ("metadatos", Bucket, clave),
            ("delete", Bucket, clave)
        }, s3.Operaciones);
        Assert.Equal(ObjetoAjeno, Assert.Single(s3.Objetos));
        Assert.Equal(CancellationToken.None, s3.TokenBorrado);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Metadatos_denegados_tras_escribir_intentan_borrar_y_no_tumban_el_arranque(bool fallaBorrado)
    {
        const string direccionPersonal = "persona@ejemplo.test";
        var registro = new RegistroQueCapturaTodo<VerificacionDataProtectionS3HostedService>();
        var falloMetadatos = new AmazonS3Exception($"La identidad IAM {direccionPersonal} no puede consultar los metadatos.")
        {
            ErrorCode = "AccessDenied",
            StatusCode = HttpStatusCode.Forbidden
        };
        var falloBorrado = fallaBorrado ? new AmazonS3Exception($"S3 no pudo borrar el objeto testigo de {direccionPersonal}.") : null;
        var s3 = new S3Falso(falloMetadatos: falloMetadatos, falloBorrado: falloBorrado);

        var error = await Record.ExceptionAsync(() => CrearSonda(s3, registro).StartAsync(CancellationToken.None));

        var clave = s3.Operaciones[0].Clave;
        Assert.Equal(new[]
        {
            ("put", Bucket, clave),
            ("metadatos", Bucket, clave),
            ("delete", Bucket, clave)
        }, s3.Operaciones);
        Assert.Contains(ObjetoAjeno, s3.Objetos);
        Assert.Equal(fallaBorrado, s3.Objetos.Contains((Bucket, clave)));
        Assert.Null(error);
        registro.DebeEstarLimpioDeDatosPersonales(direccionPersonal, clave, Bucket);
        var errores = registro.Entradas.Where(e => e.Nivel == LogLevel.Error).ToList();
        errores.Should().HaveCount(fallaBorrado ? 2 : 1);
        errores[0].Contenido.Should().Contain("Llavero de Data Protection: falló la escritura o la consulta de metadatos de prueba en S3.")
            .And.Contain("CodigoError=DataProtection.S3.VerificacionFallida")
            .And.Contain("Diagnostico=AmazonS3Exception");
        if (fallaBorrado)
            errores[1].Contenido.Should().Contain("Llavero de Data Protection: no se pudo borrar el objeto testigo de S3.")
                .And.Contain("CodigoError=DataProtection.S3.BorradoTestigoFallido")
                .And.Contain("Diagnostico=AmazonS3Exception");
    }

    [Fact]
    public async Task Una_verificacion_correcta_registra_el_exito_sin_bucket_ni_prefijo()
    {
        var registro = new RegistroQueCapturaTodo<VerificacionDataProtectionS3HostedService>();

        await CrearSonda(new S3Falso(), registro).StartAsync(CancellationToken.None);

        registro.DebeEstarLimpioDeDatosPersonales(Bucket, Prefijo, "Bucket=", "Prefijo=");
        var entrada = Assert.Single(registro.Entradas);
        Assert.Equal(LogLevel.Information, entrada.Nivel);
        entrada.Contenido.Should().Contain($"Llavero de Data Protection: S3 operativo (región {Region}). " +
            "Todas las réplicas comparten el mismo juego de claves.").And.Contain($"Region={Region}");
    }

    private static VerificacionDataProtectionS3HostedService CrearSonda(
        S3Falso s3, ILogger<VerificacionDataProtectionS3HostedService>? registro = null) => new(
        Options.Create(new DataProtectionS3Options { BucketName = Bucket, Prefijo = Prefijo, Region = Region }),
        registro ?? NullLogger<VerificacionDataProtectionS3HostedService>.Instance,
        _ => s3.CrearCliente());

    private sealed class S3Falso(
        Task? liberarPrimeraEscritura = null,
        AmazonS3Exception? falloMetadatos = null,
        AmazonS3Exception? falloBorrado = null)
    {
        public HashSet<(string Bucket, string Clave)> Objetos { get; } = [ObjetoAjeno];
        public List<(string Operacion, string Bucket, string Clave)> Operaciones { get; } = [];
        public CancellationToken TokenBorrado { get; private set; }

        public IAmazonS3 CrearCliente() => DataProtectionAwsSinInterbloqueoTests.DobleAws<IAmazonS3>.Crear(
            (metodo, argumentos) => (metodo.Name, argumentos) switch
            {
                ("PutObjectAsync", [PutObjectRequest peticion, CancellationToken _]) => EscribirAsync(peticion),
                ("GetObjectMetadataAsync", [string bucket, string clave, CancellationToken _]) => ConsultarMetadatos(bucket, clave),
                ("DeleteObjectAsync", [string bucket, string clave, CancellationToken token]) => Borrar(bucket, clave, token),
                ("Dispose", []) => null,
                _ => throw new NotSupportedException($"El doble de S3 no implementa {metodo}.")
            });

        private async Task<PutObjectResponse> EscribirAsync(PutObjectRequest peticion)
        {
            Objetos.Add((peticion.BucketName, peticion.Key));
            Operaciones.Add(("put", peticion.BucketName, peticion.Key));
            if (Operaciones.Count == 1 && liberarPrimeraEscritura is not null)
            {
                await liberarPrimeraEscritura;
            }

            return new PutObjectResponse();
        }

        private Task<GetObjectMetadataResponse> ConsultarMetadatos(string bucket, string clave)
        {
            if (!Objetos.Contains((bucket, clave)))
            {
                throw new AmazonS3Exception("El objeto testigo ya no existe.");
            }

            Operaciones.Add(("metadatos", bucket, clave));
            return falloMetadatos is null
                ? Task.FromResult(new GetObjectMetadataResponse())
                : Task.FromException<GetObjectMetadataResponse>(falloMetadatos);
        }

        private Task<DeleteObjectResponse> Borrar(string bucket, string clave, CancellationToken token)
        {
            TokenBorrado = token;
            Operaciones.Add(("delete", bucket, clave));
            if (falloBorrado is not null)
            {
                return Task.FromException<DeleteObjectResponse>(falloBorrado);
            }

            Objetos.Remove((bucket, clave));
            return Task.FromResult(new DeleteObjectResponse());
        }
    }
}
