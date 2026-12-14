using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Infrastructure.Conversion;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Tests;

public class TemporalesConversionWordTests : IDisposable
{
    private const string DireccionPersonal = "persona@ejemplo.test";

    private readonly string _raiz = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    private LibreOfficeConversorWordPdfService CrearServicio() => new(
        Options.Create(new LibreOfficeConversorWordPdfServiceOptions
        {
            RutaTemporales = _raiz,
            RutaEjecutable = Path.Combine(_raiz, "ejecutable-inexistente")
        }), NullLogger<LibreOfficeConversorWordPdfService>.Instance);

    private LimpiezaTemporalesConversionWordHostedService CrearBarrido() => new(
        Options.Create(new LibreOfficeConversorWordPdfServiceOptions { RutaTemporales = _raiz }),
        NullLogger<LimpiezaTemporalesConversionWordHostedService>.Instance);

    [Fact]
    public void El_proceso_no_hereda_el_entorno_de_la_aplicacion()
    {
        const string variable = "ConnectionStrings__PruebaDeEntornoDeConversion";
        Environment.SetEnvironmentVariable(variable, "secreto");
        try
        {
            var inicio = new System.Diagnostics.ProcessStartInfo("soffice");
            inicio.Environment.Should().ContainKey(variable, "el control: sin limitar, se hereda");

            LibreOfficeConversorWordPdfService.LimitarEntorno(inicio, _raiz);

            inicio.Environment.Should().NotContainKey(variable);
            inicio.Environment["HOME"].Should().Be(_raiz);
            inicio.Environment["TMPDIR"].Should().Be(_raiz);
            inicio.Environment.Should().ContainKey("PATH");
            inicio.Environment.Keys.Should().BeSubsetOf(
                ["PATH", "LANG", "LC_ALL", "SystemRoot", "windir", "HOME", "TMPDIR", "TMP", "TEMP"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public async Task El_perfil_de_la_conversion_lleva_el_endurecimiento()
    {
        var rutaPerfil = Path.Combine(_raiz, "perfil");

        await LibreOfficeConversorWordPdfService.EscribirPerfilEndurecidoAsync(rutaPerfil, CancellationToken.None);

        var registro = await File.ReadAllTextAsync(Path.Combine(rutaPerfil, "user", "registrymodifications.xcu"));
        System.Xml.Linq.XDocument.Parse(registro).Root!.Elements("item").Should().HaveCount(5);
        registro.Should().Contain("""BlockUntrustedRefererLinks" oor:op="fuse"><value>true""")
            .And.Contain("""DisableMacrosExecution" oor:op="fuse"><value>true""")
            .And.Contain("""DisableActiveContent" oor:op="fuse"><value>true""")
            .And.Contain("""MacroSecurityLevel" oor:op="fuse"><value>3""")
            .And.Contain("""Link" oor:op="fuse"><value>2""");
    }

    [Fact]
    public async Task Borra_el_directorio_al_fallar_la_conversion()
    {
        var servicio = CrearServicio();
        var accion = () => servicio.ConvertirAPdfAsync([1, 2, 3]);

        var fallo = await accion.Should().ThrowAsync<FalloConversionWordPdfException>();
        fallo.Which.Motivo.Should().Be(MotivoFalloConversionWordPdf.EjecutableNoDisponible);
        Directory.GetDirectories(_raiz).Should().BeEmpty();
    }

    [Fact]
    public async Task Borra_el_directorio_al_cancelarse()
    {
        var servicio = CrearServicio();
        using var cancelacion = new CancellationTokenSource();
        cancelacion.Cancel();
        var accion = () => servicio.ConvertirAPdfAsync([1, 2, 3], cancelacion.Token);

        await accion.Should().ThrowAsync<OperationCanceledException>();
        Directory.GetDirectories(_raiz).Should().BeEmpty();
    }

    [Fact]
    public void Si_falla_el_borrado_de_la_conversion_registra_el_codigo_sin_la_ruta()
    {
        var registro = new RegistroQueCapturaTodo<LibreOfficeConversorWordPdfService>();
        var servicio = new LibreOfficeConversorWordPdfService(
            Options.Create(new LibreOfficeConversorWordPdfServiceOptions()), registro);
        Directory.CreateDirectory(_raiz);
        var ruta = Path.Combine(_raiz, DireccionPersonal);
        Assert.Throws<DirectoryNotFoundException>(() => Directory.Delete(ruta, recursive: true))
            .Message.Should().Contain(DireccionPersonal);

        typeof(LibreOfficeConversorWordPdfService)
            .GetMethod("BorrarDirectorioDeTrabajo", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(servicio, [ruta]);

        registro.DebeEstarLimpioDeDatosPersonales(DireccionPersonal, _raiz);
        var entrada = registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which;
        entrada.Contenido.Should().Contain("No se pudo borrar el directorio temporal de conversión.")
            .And.Contain("CodigoError=ConversionWord.BorradoTemporalFallido")
            .And.Contain("Diagnostico=DirectoryNotFoundException");
    }

    [Fact]
    public async Task Al_arrancar_borra_solo_directorios_de_conversion_antiguos()
    {
        var antiguo = Directory.CreateDirectory(Path.Combine(_raiz, "caemanager-word2pdf-antiguo"));
        File.WriteAllText(Path.Combine(antiguo.FullName, "documento.docx"), "confidencial");
        Directory.SetLastWriteTimeUtc(antiguo.FullName, DateTime.UtcNow.AddHours(-2));
        var reciente = Directory.CreateDirectory(Path.Combine(_raiz, "caemanager-word2pdf-reciente"));
        var ajeno = Directory.CreateDirectory(Path.Combine(_raiz, "otro-directorio"));
        Directory.SetLastWriteTimeUtc(ajeno.FullName, DateTime.UtcNow.AddHours(-2));

        await CrearBarrido().StartAsync(CancellationToken.None);

        Directory.Exists(antiguo.FullName).Should().BeFalse();
        Directory.Exists(reciente.FullName).Should().BeTrue();
        Directory.Exists(ajeno.FullName).Should().BeTrue();
    }

    [Fact]
    public async Task Al_arrancar_no_borra_un_directorio_antiguo_cuya_conversion_sigue_activa()
    {
        var registro = new RegistroQueCapturaTodo<LimpiezaTemporalesConversionWordHostedService>();
        var barrido = new LimpiezaTemporalesConversionWordHostedService(
            Options.Create(new LibreOfficeConversorWordPdfServiceOptions { RutaTemporales = _raiz }), registro);
        var activo = Directory.CreateDirectory(Path.Combine(_raiz, $"caemanager-word2pdf-{DireccionPersonal}"));
        var marca = Path.Combine(activo.FullName, ".activo");
        using (new FileStream(marca, FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None))
        {
            Directory.SetLastWriteTimeUtc(activo.FullName, DateTime.UtcNow.AddHours(-2));
            Assert.Throws<IOException>(() =>
            {
                using var segundo = new FileStream(marca, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }).Message.Should().Contain(DireccionPersonal);

            await barrido.StartAsync(CancellationToken.None);

            Directory.Exists(activo.FullName).Should().BeTrue();
            registro.DebeEstarLimpioDeDatosPersonales(DireccionPersonal, _raiz);
            registro.Entradas.Should().Contain(e => e.Nivel == LogLevel.Warning
                && e.Contenido.Contains("No se pudo borrar el directorio temporal de conversión.")
                && e.Contenido.Contains("CodigoError=ConversionWord.BarridoDirectorioFallido")
                && e.Contenido.Contains("Diagnostico=IOException"));
        }
    }

    [Fact]
    public async Task Al_arrancar_borra_tambien_los_restos_antiguos_que_la_version_anterior_dejo_en_el_temporal_global()
    {
        var resto = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"caemanager-word2pdf-{Guid.NewGuid():N}"));
        try
        {
            File.WriteAllText(Path.Combine(resto.FullName, "documento.docx"), "confidencial");
            Directory.SetLastWriteTimeUtc(resto.FullName, DateTime.UtcNow.AddHours(-2));

            await CrearBarrido().StartAsync(CancellationToken.None);

            Directory.Exists(resto.FullName).Should().BeFalse();
        }
        finally
        {
            if (resto.Exists) resto.Delete(recursive: true);
        }
    }

    [Fact]
    public void La_ruta_por_defecto_cuelga_de_la_carpeta_de_la_aplicacion_y_no_del_temporal_global()
    {
        var ruta = Path.GetFullPath(new LibreOfficeConversorWordPdfServiceOptions().RutaTemporales);

        ruta.Should().StartWith(Path.GetFullPath(AppContext.BaseDirectory));
        ruta.Should().NotStartWith(Path.GetFullPath(Path.GetTempPath()));
    }

    public void Dispose()
    {
        if (Directory.Exists(_raiz)) Directory.Delete(_raiz, recursive: true);
    }
}
