using CaeManager.Domain.Blindaje42;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.InformacionCentro;
using CaeManager.Domain.Subcontratas;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.FileStorage;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// ADR-013 M2 (K-17): la reparación de adjuntos temporales recogía la evidencia Inbound por nombre; desde M2 la recoge
/// porque Inbound la aporta por el puerto de contribución. Si la composición real dejara de registrarla, el barrido dejaría
/// fuera esas claves sin fallar. Program.cs solo puede construir la reparación con <see cref="ReparacionAdjuntosTemporales.Crear"/>
/// (el constructor es interno), así que esto fija la misma vía que usa el modo de mantenimiento.
/// </summary>
public class ReferenciasArchivoEnLaComposicionTests
{
    [Fact]
    public void La_reparacion_creada_desde_la_composicion_real_recoge_las_claves_de_cada_modulo()
    {
        var servicios = new ServiceCollection();
        servicios.AddInfrastructure(new ConfigurationBuilder().Build(), new EntornoFalso());
        using var proveedor = servicios.BuildServiceProvider();
        using var scope = proveedor.CreateScope();
        using var db = new DbContext(new DbContextOptionsBuilder().Options);

        var reparacion = ReparacionAdjuntosTemporales.Crear(scope.ServiceProvider, db);

        reparacion.CamposAportados.Select(c => (c.Entidad, c.Campo))
            .Should().Contain([(typeof(EvidenciaInbound), "ArchivoUrl"), (typeof(VersionInformacionCentro), "ArchivoUrl"),
                (typeof(AdjuntoMensaje), "ArchivoUrl"), (typeof(SolicitudCertificacionTgss), "EvidenciaArchivoRuta"),
                (typeof(VerificacionExternaSubcontrata), "EvidenciaArchivoRuta")]);
    }

    /// <summary>
    /// Revisión Codex de la #2247, ronda 1: sin la contribución de un módulo declarado, <c>--aplicar</c> podría renombrar
    /// un archivo que una referencia no recogida comparte. La reparación no se crea, y el error nombra el módulo.
    /// </summary>
    [Fact]
    public void Sin_la_contribucion_de_un_modulo_declarado_la_reparacion_no_se_crea()
    {
        var servicios = new ServiceCollection();
        servicios.AddSingleton(new ModulosConReferenciasArchivo(["Inbound"]));
        using var proveedor = servicios.BuildServiceProvider();
        using var db = new DbContext(new DbContextOptionsBuilder().Options);

        var crear = () => ReparacionAdjuntosTemporales.Crear(proveedor, db);

        crear.Should().Throw<InvalidOperationException>().WithMessage("*Inbound*no se ejecuta*");
    }

    [Fact]
    public void Sin_la_declaracion_de_modulos_la_reparacion_no_se_crea()
    {
        var servicios = new ServiceCollection();
        servicios.AddSingleton<IContribucionReferenciasArchivo, CaeManager.Infrastructure.Inbound.FileStorage.ReferenciasArchivoInbound>();
        using var proveedor = servicios.BuildServiceProvider();
        using var db = new DbContext(new DbContextOptionsBuilder().Options);

        var crear = () => ReparacionAdjuntosTemporales.Crear(proveedor, db);

        crear.Should().Throw<InvalidOperationException>().WithMessage("*no declara*");
    }

    /// <summary>Revisión Codex de la #2247, ronda 2: una declaración vacía no deja pasar la reparación sin contribuciones.</summary>
    [Fact]
    public void Con_la_declaracion_de_modulos_vacia_la_reparacion_no_se_crea()
    {
        var servicios = new ServiceCollection();
        servicios.AddSingleton(new ModulosConReferenciasArchivo([]));
        using var proveedor = servicios.BuildServiceProvider();
        using var db = new DbContext(new DbContextOptionsBuilder().Options);

        var crear = () => ReparacionAdjuntosTemporales.Crear(proveedor, db);

        crear.Should().Throw<InvalidOperationException>().WithMessage("*vacía*no se ejecuta*");
    }

    /// <summary>
    /// Revisión Codex de la #2247, ronda 2: un segundo registro de la declaración no tapa al primero. Aquí el segundo,
    /// vacío, dejaría fuera a Inbound si solo contara el último.
    /// </summary>
    [Fact]
    public void Con_dos_declaraciones_de_modulos_la_reparacion_no_se_crea()
    {
        var servicios = new ServiceCollection();
        servicios.AddSingleton(new ModulosConReferenciasArchivo(["Inbound"]));
        servicios.AddSingleton<IContribucionReferenciasArchivo, CaeManager.Infrastructure.Inbound.FileStorage.ReferenciasArchivoInbound>();
        servicios.AddSingleton(new ModulosConReferenciasArchivo([]));
        using var proveedor = servicios.BuildServiceProvider();
        using var db = new DbContext(new DbContextOptionsBuilder().Options);

        var crear = () => ReparacionAdjuntosTemporales.Crear(proveedor, db);

        crear.Should().Throw<InvalidOperationException>().WithMessage("*más de una vez*no se ejecuta*");
    }

    /// <summary>
    /// Deuda baja de la revisión de la #2247: un módulo que aporta dos veces su contribución es un error de composición, y
    /// la reparación no se crea; el error nombra el módulo.
    /// </summary>
    [Fact]
    public void Con_la_contribucion_de_un_modulo_registrada_dos_veces_la_reparacion_no_se_crea()
    {
        var servicios = new ServiceCollection();
        servicios.AddSingleton(new ModulosConReferenciasArchivo(["Inbound"]));
        servicios.AddSingleton<IContribucionReferenciasArchivo, CaeManager.Infrastructure.Inbound.FileStorage.ReferenciasArchivoInbound>();
        servicios.AddSingleton<IContribucionReferenciasArchivo, CaeManager.Infrastructure.Inbound.FileStorage.ReferenciasArchivoInbound>();
        using var proveedor = servicios.BuildServiceProvider();
        using var db = new DbContext(new DbContextOptionsBuilder().Options);

        var crear = () => ReparacionAdjuntosTemporales.Crear(proveedor, db);

        crear.Should().Throw<InvalidOperationException>().WithMessage("*Inbound*más de una vez*no se ejecuta*");
    }

    /// <summary>
    /// La composición real declara una sola vez y cada módulo declarado aporta su contribución una sola vez. El proyecto
    /// no expone un <c>WebApplicationFactory</c>: el contenedor se arma con <c>AddInfrastructure</c>, y el barrido de
    /// <c>src</c> de abajo fija que ninguna otra pieza de la composición (Program.cs incluido) registra la declaración ni
    /// contribuciones.
    /// </summary>
    [Fact]
    public void La_composicion_real_declara_una_sola_vez_los_modulos_y_cada_uno_aporta()
    {
        var servicios = new ServiceCollection();
        servicios.AddInfrastructure(new ConfigurationBuilder().Build(), new EntornoFalso());
        using var proveedor = servicios.BuildServiceProvider();

        var declaracion = proveedor.GetServices<ModulosConReferenciasArchivo>().Should().ContainSingle().Subject;
        declaracion.Modulos.Should().BeEquivalentTo("Outbound", "Inbound");
        var aportan = proveedor.GetServices<IContribucionReferenciasArchivo>().Select(c => c.Modulo).ToList();
        declaracion.Modulos.Should().OnlyContain(m => aportan.Contains(m));
        aportan.Should().OnlyHaveUniqueItems("cada módulo aporta una sola vez");
    }

    /// <summary>Sin este registro, la consulta de accesos enseñaría un identificador en lugar del certificado abierto, sin ningún error.</summary>
    [Fact]
    public void La_composicion_real_registra_los_titulos_de_las_evidencias_Inbound()
    {
        var servicios = new ServiceCollection();
        servicios.AddInfrastructure(new ConfigurationBuilder().Build(), new EntornoFalso());

        servicios.Where(s => s.ServiceType == typeof(CaeManager.Application.Auditoria.IContribucionTitulosDocumentoSensible))
            .Should().ContainSingle().Which.ImplementationType.Should()
            .Be(typeof(CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.TitulosEvidenciasInbound));
    }

    /// <summary>Sin este registro, restaurar un Trabajador superaría el límite de su contrato de acceso sin ningún error.</summary>
    [Fact]
    public void La_composicion_real_registra_la_regla_de_plazas_al_restaurar_un_Trabajador()
    {
        var servicios = new ServiceCollection();
        servicios.AddInfrastructure(new ConfigurationBuilder().Build(), new EntornoFalso());

        servicios.Where(s => s.ServiceType == typeof(CaeManager.Application.Trabajadores.IReglaAlRestaurarTrabajador))
            .Should().ContainSingle().Which.ImplementationType.Should()
            .Be(typeof(CaeManager.Application.Inbound.ConsentimientoLectura.PlazasAlRestaurarTrabajador));
    }

    /// <summary>
    /// Barrido de mejor esfuerzo sobre el texto de <c>src</c>: cuenta cada mención de los dos nombres, sea cual sea la
    /// forma del registro (genérico, también partido en líneas, <c>typeof</c>, <c>ServiceDescriptor</c> o fábrica que
    /// nombre el tipo), y exige que solo aparezcan en los ficheros que los definen, consumen, implementan o registran, por
    /// ruta relativa completa. No ve un registro que no nombre ninguno de los dos tipos (por ejemplo, un escaneo de
    /// ensamblados); ese caso solo lo detecta <c>Crear</c> en ejecución.
    /// </summary>
    [Fact]
    public void Solo_la_composicion_de_Infrastructure_registra_la_declaracion_y_las_contribuciones()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CaeManager.slnx")))
            dir = Path.GetDirectoryName(dir);
        dir.Should().NotBeNull("se necesita la raíz del repositorio para leer src");
        var fuentes = Directory.EnumerateFiles(Path.Combine(dir!, "src"), "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(dir!, f).Replace('\\', '/'))
            .Where(f => !f.Contains("/obj/") && !f.Contains("/bin/"))
            .Select(f => (Fichero: f, Texto: File.ReadAllText(Path.Combine(dir!, f))))
            .Where(f => Mencion.IsMatch(f.Texto))
            .ToDictionary(f => f.Fichero, f => f.Texto);

        var servicios = new ServiceCollection();
        servicios.AddInfrastructure(new ConfigurationBuilder().Build(), new EntornoFalso());
        using var proveedor = servicios.BuildServiceProvider();
        var modulos = proveedor.GetServices<ModulosConReferenciasArchivo>().Single().Modulos;
        modulos.Should().BeEquivalentTo("Outbound", "Inbound");
        var composicion = fuentes[Composicion];
        fuentes.Remove(Composicion);
        foreach (var modulo in modulos)
        {
            var ruta = $"src/CaeManager.Infrastructure/{modulo}/FileStorage/ReferenciasArchivo{modulo}.cs";
            SoloImplementa(fuentes[ruta], modulo).Should().BeTrue(ruta);
            fuentes.Remove(ruta);
        }
        SoloRegistrosDeclarados(composicion, modulos).Should().BeTrue();
        fuentes.Keys.Should().BeEquivalentTo(
            "src/CaeManager.Infrastructure/FileStorage/ContribucionReferenciasArchivo.cs",
            "src/CaeManager.Infrastructure/FileStorage/ReparacionAdjuntosTemporales.cs");
    }

    private const string Composicion =
        "src/CaeManager.Infrastructure/DependencyInjection/InfrastructureServiceCollectionExtensions.cs";
    private static readonly System.Text.RegularExpressions.Regex Mencion = new(
        @"\b(ModulosConReferenciasArchivo|IContribucionReferenciasArchivo)\b");

    private static bool SoloImplementa(string texto, string modulo) =>
        Mencion.Matches(texto).Count == 1
        && texto.Contains($"public sealed class ReferenciasArchivo{modulo} : IContribucionReferenciasArchivo", StringComparison.Ordinal);

    private static bool SoloRegistrosDeclarados(string texto, IReadOnlyCollection<string> modulos)
    {
        // Exigir el registro exacto de cada módulo y agotar todas las menciones. Cualquier otra forma de registro
        // que nombre el puerto deja una mención sobrante, también si se reparte entre varias líneas.
        const string declaracion = "services.AddSingleton(new CaeManager.Infrastructure.FileStorage.ModulosConReferenciasArchivo(";
        foreach (var modulo in modulos)
        {
            var registro = new System.Text.RegularExpressions.Regex(
                @"\bservices\.AddSingleton<CaeManager\.Infrastructure\.FileStorage\.IContribucionReferenciasArchivo,\s*"
                + $@"CaeManager\.Infrastructure\.{modulo}\.FileStorage\.ReferenciasArchivo{modulo}>\(\);");
            if (registro.Matches(texto).Count != 1)
                return false;
            texto = registro.Replace(texto, string.Empty, 1);
        }
        return texto.Contains(declaracion, StringComparison.Ordinal) && Mencion.Matches(texto).Count == 1;
    }

    [Fact]
    public void El_barrido_detecta_un_registro_duplicado_ausente_o_en_el_modulo()
    {
        const string declaracion = "services.AddSingleton(new CaeManager.Infrastructure.FileStorage.ModulosConReferenciasArchivo([\"Inbound\"]));";
        const string registro = "services.AddSingleton<CaeManager.Infrastructure.FileStorage.IContribucionReferenciasArchivo,\n"
            + "CaeManager.Infrastructure.Inbound.FileStorage.ReferenciasArchivoInbound>();";
        const string clase = "public sealed class ReferenciasArchivoInbound : IContribucionReferenciasArchivo";

        SoloRegistrosDeclarados(declaracion + registro, ["Inbound"]).Should().BeTrue();
        SoloRegistrosDeclarados(declaracion + registro + registro, ["Inbound"]).Should().BeFalse();
        SoloRegistrosDeclarados(declaracion, ["Inbound"]).Should().BeFalse();
        SoloRegistrosDeclarados(registro, ["Inbound"]).Should().BeFalse();
        SoloRegistrosDeclarados(declaracion + registro, ["Outbound"]).Should().BeFalse();
        SoloImplementa(clase, "Inbound").Should().BeTrue();
        SoloImplementa(clase + " { " + registro + " }", "Inbound").Should().BeFalse();
        SoloImplementa(registro, "Inbound").Should().BeFalse();
    }

    private sealed class EntornoFalso : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "CaeManager";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
