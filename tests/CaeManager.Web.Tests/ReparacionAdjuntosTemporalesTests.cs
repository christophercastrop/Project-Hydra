using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Application.Common;
using CaeManager.Infrastructure.FileStorage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Data.Common;

namespace CaeManager.Web.Tests;

public sealed class ReparacionAdjuntosTemporalesTests : IDisposable
{
    private readonly string raiz = Path.Combine(Path.GetTempPath(), $"hydra-reparacion-{Guid.NewGuid():N}");
    private const string Temporal = "tenant/documento.PDF.tmp-0123456789abcdef0123456789abcdef";
    private const string Definitivo = "tenant/documento.pdf";

    public ReparacionAdjuntosTemporalesTests() => Directory.CreateDirectory(Path.Combine(raiz, "tenant"));

    [Fact]
    public async Task DetectaReferenciadoEIgnoraHuerfano()
    {
        await using var db = await CrearContexto(Temporal);
        await Escribir(Temporal);
        await Escribir("tenant/huerfano.pdf.tmp-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");

        var resultado = await new ReparacionAdjuntosTemporales(db, []).EjecutarAsync(raiz);

        var encontrado = Assert.Single(resultado);
        Assert.Equal(new AdjuntoTemporalDefinitivo(Temporal, Definitivo, true), encontrado);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(raiz, "tenant")).Length);
    }

    [Fact]
    public async Task SimularPorDefectoNoCambiaNiDiscoNiBaseDeDatos()
    {
        await using var db = await CrearContexto(Temporal);
        await Escribir(Temporal);

        await new ReparacionAdjuntosTemporales(db, []).EjecutarAsync(raiz);

        Assert.True(File.Exists(Ruta(Temporal)));
        Assert.False(File.Exists(Ruta(Definitivo)));
        Assert.Single(Directory.GetFiles(raiz, "*", SearchOption.AllDirectories));
        db.ChangeTracker.Clear();
        Assert.Equal(Temporal, (await db.Adjuntos.SingleAsync()).ArchivoUrl);
    }

    [Fact]
    public async Task AplicarRenombraConservaContenidoYEsIdempotente()
    {
        await using var db = await CrearContexto(Temporal);
        await Escribir(Temporal);
        var servicio = new ReparacionAdjuntosTemporales(db, []);

        Assert.Single(await servicio.EjecutarAsync(raiz, aplicar: true));
        Assert.Empty(await servicio.EjecutarAsync(raiz, aplicar: true));

        Assert.False(File.Exists(Ruta(Temporal)));
        Assert.Equal("contenido intacto", await File.ReadAllTextAsync(Ruta(Definitivo)));
        db.ChangeTracker.Clear();
        Assert.Equal(Definitivo, (await db.Adjuntos.SingleAsync()).ArchivoUrl);
    }

    [Fact]
    public async Task SiRenombrarFallaNoTocaBaseNiSobrescribeDestino()
    {
        await using var db = await CrearContexto(Temporal);
        await Escribir(Temporal);
        await File.WriteAllTextAsync(Ruta(Definitivo), "no sobrescribir");

        await Assert.ThrowsAsync<IOException>(() => new ReparacionAdjuntosTemporales(db, []).EjecutarAsync(raiz, true));

        db.ChangeTracker.Clear();
        Assert.Equal(Temporal, (await db.Adjuntos.SingleAsync()).ArchivoUrl);
        Assert.Equal("contenido intacto", await File.ReadAllTextAsync(Ruta(Temporal)));
        Assert.Equal("no sobrescribir", await File.ReadAllTextAsync(Ruta(Definitivo)));
    }

    [Fact]
    public async Task SiBaseFallaRevierteRenombradoSinBorrar()
    {
        await using var db = await CrearContexto(Temporal);
        await Escribir(Temporal);
        db.FallarGuardado = true;

        await Assert.ThrowsAsync<DbUpdateException>(() => new ReparacionAdjuntosTemporales(db, []).EjecutarAsync(raiz, true));

        db.ChangeTracker.Clear();
        Assert.Equal(Temporal, (await db.Adjuntos.SingleAsync()).ArchivoUrl);
        Assert.Equal("contenido intacto", await File.ReadAllTextAsync(Ruta(Temporal)));
        Assert.False(File.Exists(Ruta(Definitivo)));
    }

    [Fact]
    public async Task ActualizaTodasLasReferenciasAlMismoFichero()
    {
        await using var db = await CrearContexto(Temporal, Temporal);
        await Escribir(Temporal);

        Assert.Single(await new ReparacionAdjuntosTemporales(db, []).EjecutarAsync(raiz, true));

        db.ChangeTracker.Clear();
        Assert.All(await db.Adjuntos.ToListAsync(), a => Assert.Equal(Definitivo, a.ArchivoUrl));
    }

    [Fact]
    public async Task RecuperaExtensionDelNombreOriginalCuandoElNombreEnDiscoLaPerdio()
    {
        var referencia = "tenant/identificador.tmp-0123456789abcdef0123456789abcdef";
        await using var db = await CrearContexto(referencia);
        db.Entry(await db.Adjuntos.SingleAsync()).Property("NombreArchivo").CurrentValue = "informe.PDF.tmp-1";
        using (AmbitoTenantExplicito.Establecer((await db.Adjuntos.SingleAsync()).TenantId))
            await db.SaveChangesAsync();
        await Escribir(referencia);

        Assert.Equal("tenant/identificador.pdf", Assert.Single(
            await new ReparacionAdjuntosTemporales(db, []).EjecutarAsync(raiz, true)).RutaNueva);
    }

    [Fact]
    public async Task ConUnaExtensionOriginalQueNoSeGuardaNoTomaLaDeLaReferencia()
    {
        await using var db = await CrearContexto(Temporal);
        db.Entry(await db.Adjuntos.SingleAsync()).Property("NombreArchivo").CurrentValue = "informe." + new string('x', 20);
        using (AmbitoTenantExplicito.Establecer((await db.Adjuntos.SingleAsync()).TenantId))
            await db.SaveChangesAsync();
        await Escribir(Temporal);

        var reparado = Assert.Single(await new ReparacionAdjuntosTemporales(db, []).EjecutarAsync(raiz, true));

        Assert.Equal("tenant/documento", reparado.RutaNueva);
        Assert.False(reparado.ExtensionRecuperada);
        Assert.True(File.Exists(Ruta("tenant/documento")));
    }

    [Theory]
    [InlineData("informe.pdf")]
    [InlineData("informe.yyyyyyyyyyyyyyyyyyyy")]
    public async Task RechazaReferenciasCompartidasSiSusExtensionesDiscrepanAunqueNoSeGuarden(string primero)
    {
        await using var db = await CrearContexto(Temporal, Temporal);
        var adjuntos = await db.Adjuntos.ToListAsync();
        foreach (var (adjunto, nombre) in adjuntos.Zip([primero, "informe." + new string('x', 20)]))
        {
            db.Entry(adjunto).Property("NombreArchivo").CurrentValue = nombre;
            using (AmbitoTenantExplicito.Establecer(adjunto.TenantId))
                await db.SaveChangesAsync();
        }
        await Escribir(Temporal);

        await Assert.ThrowsAsync<InvalidOperationException>(() => new ReparacionAdjuntosTemporales(db, []).EjecutarAsync(raiz, true));

        Assert.Equal("contenido intacto", await File.ReadAllTextAsync(Ruta(Temporal)));
    }

    [Fact]
    public async Task ReparaTambienUnaReferenciaEliminadaSinNingunaVigente()
    {
        // La papelera puede restaurarla: su blob tiene que entrar en la copia de seguridad.
        await using var db = await CrearContexto();
        var eliminada = Documento.DeTrabajador(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 10, 26), VigenciaDocumento.NoCaduca, Temporal);
        eliminada.MarcarComoEliminado(Guid.NewGuid());
        db.Documentos.Add(eliminada);
        db.Entry(eliminada).Property("TenantId").CurrentValue = Guid.NewGuid();
        await db.SaveChangesAsync();
        await Escribir(Temporal);

        Assert.Single(await new ReparacionAdjuntosTemporales(db, []).EjecutarAsync(raiz, true));

        Assert.False(File.Exists(Ruta(Temporal)));
        Assert.Equal("contenido intacto", await File.ReadAllTextAsync(Ruta(Definitivo)));
        db.ChangeTracker.Clear();
        Assert.Equal(Definitivo, (await db.Documentos.IgnoreQueryFilters().SingleAsync()).ArchivoUrl);
    }

    [Fact]
    public async Task ReanudaSiElDestinoYaGuardaElContenidoYSoloActualizaLaReferencia()
    {
        await using var db = await CrearContexto(Temporal);
        await Escribir(Definitivo);

        var reparado = Assert.Single(await new ReparacionAdjuntosTemporales(db, []).EjecutarAsync(raiz, true));

        Assert.True(reparado.DestinoOcupado);
        Assert.False(reparado.NoSeModifica);
        Assert.Equal("contenido intacto", await File.ReadAllTextAsync(Ruta(Definitivo)));
        db.ChangeTracker.Clear();
        Assert.Equal(Definitivo, (await db.Adjuntos.SingleAsync()).ArchivoUrl);
    }

    [Fact]
    public async Task ReanudaSiElArchivoYaSeRenombroConUnaExtensionQueHoyNoSeGuarda()
    {
        const string renombrado = "tenant/documento.extension-de-mas-de-veinte";
        await using var db = await CrearContexto("tenant/documento.EXTENSION-de-mas-de-veinte.tmp-0123456789abcdef0123456789abcdef");
        await Escribir(renombrado);

        var reparado = Assert.Single(await new ReparacionAdjuntosTemporales(db, []).EjecutarAsync(raiz, true));

        Assert.Equal(renombrado, reparado.RutaNueva);
        Assert.Equal("contenido intacto", await File.ReadAllTextAsync(Ruta(renombrado)));
        db.ChangeTracker.Clear();
        Assert.Equal(renombrado, (await db.Adjuntos.SingleAsync()).ArchivoUrl);
    }

    [Fact]
    public async Task ReanudaConLaExtensionLargaDelNombreOriginalAntesQueConLaDeLaReferencia()
    {
        const string renombrado = "tenant/documento.extension-del-nombre-original";
        await using var db = await CrearContexto(ReferenciaDeExtensionLarga);
        await PonerNombreOriginal(db, "informe.EXTENSION-del-nombre-original");
        await Escribir(renombrado);
        await Escribir("tenant/documento.extension-de-mas-de-veinte");

        var reparado = Assert.Single(await new ReparacionAdjuntosTemporales(db, []).EjecutarAsync(raiz, true));

        Assert.Equal(renombrado, reparado.RutaNueva);
        db.ChangeTracker.Clear();
        Assert.Equal(renombrado, (await db.Adjuntos.SingleAsync()).ArchivoUrl);
    }

    /// <summary>El nombre original declara otra extensión: ese archivo no lo dejó una reparación de esta referencia.</summary>
    [Theory]
    [InlineData("informe.pdf")]
    [InlineData("informe.extension-del-nombre-original")]
    public async Task NoReanudaConUnArchivoQueSoloCoincideConLaExtensionDeLaReferencia(string nombreOriginal)
    {
        await using var db = await CrearContexto(ReferenciaDeExtensionLarga);
        await PonerNombreOriginal(db, nombreOriginal);
        await Escribir("tenant/documento.extension-de-mas-de-veinte");

        var informado = Assert.Single(await new ReparacionAdjuntosTemporales(db, []).EjecutarAsync(raiz, true));

        Assert.False(informado.ExisteEnDisco);
        Assert.False(informado.DestinoOcupado);
        Assert.True(informado.NoSeModifica);
        db.ChangeTracker.Clear();
        Assert.Equal(ReferenciaDeExtensionLarga, (await db.Adjuntos.SingleAsync()).ArchivoUrl);
    }

    [Fact]
    public async Task SinOrigenNoEligeEntreElArchivoDeExtensionLargaYOtroSinExtension()
    {
        await using var db = await CrearContexto(ReferenciaDeExtensionLarga);
        await Escribir("tenant/documento.extension-de-mas-de-veinte");
        await File.WriteAllTextAsync(Ruta("tenant/documento"), "ajeno");
        var avisos = new RegistroAvisos();

        var informado = Assert.Single(await new ReparacionAdjuntosTemporales(db, [], avisos).EjecutarAsync(raiz, true));

        Assert.True(informado.NoSeModifica);
        Assert.Contains(avisos.Mensajes, m => m.Contains("puede ser de otro archivo"));
        Assert.Equal("contenido intacto", await File.ReadAllTextAsync(Ruta("tenant/documento.extension-de-mas-de-veinte")));
        db.ChangeTracker.Clear();
        Assert.Equal(ReferenciaDeExtensionLarga, (await db.Adjuntos.SingleAsync()).ArchivoUrl);
    }

    /// <summary>
    /// Dos temporales que van al mismo destino, y solo queda el archivo de uno: el otro no se apunta a él, tampoco en la segunda
    /// ejecución, cuando la referencia del primero ya no es temporal.
    /// </summary>
    [Theory]
    [InlineData("tenant/documento.pdf.tmp-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "tenant/documento.pdf.tmp-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "tenant/documento.pdf")]
    [InlineData("tenant/documento.extension-larga-de-uno.tmp-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "tenant/documento.extension-larga-del-otro.tmp-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "tenant/documento")]
    public async Task SinOrigenNoTomaElArchivoDeOtroTemporalConElMismoDestino(string conArchivo, string sinArchivo, string destino)
    {
        await using var db = await CrearContexto(conArchivo, sinArchivo);
        foreach (var adjunto in await db.Adjuntos.ToListAsync())
        {
            db.Entry(adjunto).Property("NombreArchivo").CurrentValue = "informe";
            using (AmbitoTenantExplicito.Establecer(adjunto.TenantId))
                await db.SaveChangesAsync();
        }
        await Escribir(conArchivo);

        for (var vez = 0; vez < 2; vez++)
        {
            db.ChangeTracker.Clear();
            await new ReparacionAdjuntosTemporales(db, []).EjecutarAsync(raiz, true);

            db.ChangeTracker.Clear();
            Assert.Equal(
                new[] { destino, sinArchivo }.Order(StringComparer.Ordinal),
                (await db.Adjuntos.ToListAsync()).Select(a => a.ArchivoUrl).Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    public async Task AlQuitarUnaExtensionLargaNoDejaOtroSufijoTemporalAlFinal()
    {
        const string referencia = "tenant/documento.tmp-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.extension-de-mas-de-veinte.tmp-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        await using var db = await CrearContexto(referencia);
        await PonerNombreOriginal(db, "informe");
        await Escribir(referencia);

        Assert.Equal("tenant/documento", Assert.Single(await new ReparacionAdjuntosTemporales(db, []).EjecutarAsync(raiz, true)).RutaNueva);
        Assert.Empty(await new ReparacionAdjuntosTemporales(db, []).EjecutarAsync(raiz, true));
        Assert.True(File.Exists(Ruta("tenant/documento")));
    }

    private const string ReferenciaDeExtensionLarga = "tenant/documento.EXTENSION-de-mas-de-veinte.tmp-0123456789abcdef0123456789abcdef";

    private static async Task PonerNombreOriginal(ContextoPrueba db, string nombre)
    {
        var adjunto = await db.Adjuntos.SingleAsync();
        db.Entry(adjunto).Property("NombreArchivo").CurrentValue = nombre;
        using (AmbitoTenantExplicito.Establecer(adjunto.TenantId))
            await db.SaveChangesAsync();
    }

    [Fact]
    public async Task ReanudaConAmbasRutasDelMismoContenidoSinBorrarNinguna()
    {
        await using var db = await CrearContexto(Temporal);
        await Escribir(Temporal);
        await Escribir(Definitivo);

        Assert.Single(await new ReparacionAdjuntosTemporales(db, []).EjecutarAsync(raiz, true));

        Assert.True(File.Exists(Ruta(Temporal)));
        Assert.True(File.Exists(Ruta(Definitivo)));
        db.ChangeTracker.Clear();
        Assert.Equal(Definitivo, (await db.Adjuntos.SingleAsync()).ArchivoUrl);
    }

    [Fact]
    public async Task ActualizaReferenciaEliminadaSiComparteBlobConUnaVigente()
    {
        await using var db = await CrearContexto(Temporal);
        var eliminada = Documento.DeTrabajador(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 10, 26), VigenciaDocumento.NoCaduca, Temporal);
        eliminada.MarcarComoEliminado(Guid.NewGuid());
        db.Documentos.Add(eliminada);
        db.Entry(eliminada).Property("TenantId").CurrentValue = Guid.NewGuid();
        await db.SaveChangesAsync();
        await Escribir(Temporal);

        Assert.Single(await new ReparacionAdjuntosTemporales(db, []).EjecutarAsync(raiz, true));

        db.ChangeTracker.Clear();
        Assert.Equal(Definitivo, (await db.Documentos.SingleAsync()).ArchivoUrl);
        Assert.Equal(Definitivo, (await db.Adjuntos.SingleAsync()).ArchivoUrl);
    }

    [Fact]
    public async Task SiCommitFallaDespuesDeConfirmarseConservaAmbasRutas()
    {
        await using var db = await CrearContexto(Temporal);
        await Escribir(Temporal);
        db.FallarConfirmacion = true;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ReparacionAdjuntosTemporales(db, []).EjecutarAsync(raiz, true));

        Assert.Contains("incierta", error.Message);
        db.ChangeTracker.Clear();
        Assert.Equal(Definitivo, (await db.Adjuntos.SingleAsync()).ArchivoUrl);
        Assert.Equal("contenido intacto", await File.ReadAllTextAsync(Ruta(Temporal)));
        Assert.Equal("contenido intacto", await File.ReadAllTextAsync(Ruta(Definitivo)));
    }

    [Fact]
    public async Task RechazaReferenciasFueraDelAlmacen()
    {
        await using var db = await CrearContexto("../ajeno.pdf.tmp-0123456789abcdef0123456789abcdef");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ReparacionAdjuntosTemporales(db, []).EjecutarAsync(raiz, true));
        Assert.Equal("../ajeno.pdf.tmp-0123456789abcdef0123456789abcdef", (await db.Adjuntos.SingleAsync()).ArchivoUrl);
    }

    [Theory]
    [InlineData("tenant/documento.pdf.tmp-1")]
    [InlineData("tenant/documento.pdf.tmp-gggggggggggggggggggggggggggggggg")]
    [InlineData("tenant/documento.pdf.tmp-0123456789abcdef0123456789abcdef.extra")]
    [InlineData("tenant/documento.pdf")]
    public async Task IgnoraNombresQueNoSonElSufijoExacto(string referencia)
    {
        await using var db = await CrearContexto(referencia);
        await Escribir(referencia);
        Assert.Empty(await new ReparacionAdjuntosTemporales(db, []).EjecutarAsync(raiz, true));
        Assert.True(File.Exists(Ruta(referencia)));
    }

    [Fact]
    public async Task InformaReferenciaAusenteYAplicarLaDejaIntactaSinDetenerElResto()
    {
        const string otra = "tenant/otro.pdf.tmp-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        await using var db = await CrearContexto(Temporal, otra);
        await Escribir(otra);
        var avisos = new RegistroAvisos();
        var servicio = new ReparacionAdjuntosTemporales(db, [], avisos);
        Assert.False(Assert.Single(await servicio.EjecutarAsync(raiz), r => r.RutaAnterior == Temporal).ExisteEnDisco);

        var aplicados = await servicio.EjecutarAsync(raiz, true);

        Assert.Equal(2, aplicados.Count);
        Assert.Contains(avisos.Mensajes, m => m.Contains("sin fichero en disco"));
        db.ChangeTracker.Clear();
        var rutas = (await db.Adjuntos.ToListAsync()).Select(a => a.ArchivoUrl).ToList();
        Assert.Contains(Temporal, rutas);
        Assert.Contains("tenant/otro.pdf", rutas);
    }

    [Theory]
    [InlineData("tenant/documento.PDF.TMP-AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA.tmp-0123456789abcdef0123456789abcdef", "tenant/documento.pdf")]
    [InlineData("tenant/documento.tmp-0123456789abcdef0123456789abcdef", "tenant/documento")]
    public async Task UsaElMismoCriterioDeExtensionQueGuardar(string referencia, string destino)
    {
        await using var db = await CrearContexto(referencia);
        await Escribir(referencia);
        Assert.Equal(destino, Assert.Single(await new ReparacionAdjuntosTemporales(db, []).EjecutarAsync(raiz, true)).RutaNueva);
        Assert.True(File.Exists(Ruta(destino)));
    }

    [Fact]
    public async Task SinExtensionRecuperableNoLaInventaYAvisaConElIdSinNombres()
    {
        var referencia = "tenant/0123456789abcdef0123456789abcdef.tmp-0123456789abcdef0123456789abcdef";
        await using var db = await CrearContexto(referencia);
        var id = (await db.Adjuntos.SingleAsync()).Id;
        db.ChangeTracker.Clear();
        await Escribir(referencia);
        var avisos = new RegistroAvisos();

        var reparado = Assert.Single(await new ReparacionAdjuntosTemporales(db, [], avisos).EjecutarAsync(raiz, true));

        Assert.Equal("tenant/0123456789abcdef0123456789abcdef", reparado.RutaNueva);
        Assert.False(reparado.ExtensionRecuperada);
        var aviso = Assert.Single(avisos.Mensajes);
        Assert.Contains(nameof(AdjuntoMensaje), aviso);
        Assert.Contains(id.ToString(), aviso);
        Assert.DoesNotContain("tenant/", aviso);
        Assert.DoesNotContain("documento", aviso);
    }

    [Fact]
    public async Task ConExtensionRecuperadaNoAvisa()
    {
        await using var db = await CrearContexto(Temporal);
        await Escribir(Temporal);
        var avisos = new RegistroAvisos();

        Assert.True(Assert.Single(await new ReparacionAdjuntosTemporales(db, [], avisos).EjecutarAsync(raiz)).ExtensionRecuperada);
        Assert.Empty(avisos.Mensajes);
    }

    [Fact]
    public void ComandoExigeAplicarExplicito()
    {
        Assert.False(ReparacionAdjuntosTemporales.Aplicar([ReparacionAdjuntosTemporales.Argumento]));
        Assert.False(ReparacionAdjuntosTemporales.Aplicar(["--simular"]));
        Assert.True(ReparacionAdjuntosTemporales.Aplicar(["--aplicar"]));
        Assert.Throws<ArgumentException>(() => ReparacionAdjuntosTemporales.Aplicar(["--simular", "--aplicar"]));
    }

    /// <summary>
    /// ADR-013 M2 (K-17): el campo que un módulo aporta por el puerto de contribución se repara igual que uno que la
    /// reparación nombra, en el sitio de la recogida que tenía la evidencia Inbound (tras los adjuntos de mensaje); sin la
    /// contribución, el barrido no lo ve.
    /// </summary>
    [Fact]
    public async Task ReparaLosCamposQueUnModuloAportaPorElPuertoDeContribucion()
    {
        const string deModulo = "tenant/evidencia.pdf.tmp-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        await using var db = await CrearContexto(Temporal);
        db.AdjuntosDeModulo.Add(new AdjuntoDeModulo { TenantId = Guid.NewGuid(), ArchivoUrl = deModulo, NombreArchivoOriginal = "evidencia.pdf" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await Escribir(Temporal);
        await Escribir(deModulo);

        Assert.Equal(new[] { Temporal }, (await new ReparacionAdjuntosTemporales(db, []).EjecutarAsync(raiz)).Select(r => r.RutaAnterior));

        var aplicados = await new ReparacionAdjuntosTemporales(db, [new ContribucionDePrueba()]).EjecutarAsync(raiz, true);

        Assert.Equal(new[] { Temporal, deModulo }, aplicados.Select(r => r.RutaAnterior));
        db.ChangeTracker.Clear();
        Assert.Equal("tenant/evidencia.pdf", (await db.AdjuntosDeModulo.SingleAsync()).ArchivoUrl);
        Assert.Equal("contenido intacto", await File.ReadAllTextAsync(Ruta("tenant/evidencia.pdf")));
    }

    private sealed class ContribucionDePrueba : IContribucionReferenciasArchivo
    {
        public string Modulo => "Prueba";

        public IReadOnlyList<CampoReferenciaArchivo> Campos { get; } =
            [CampoReferenciaArchivo.De<AdjuntoDeModulo>(nameof(AdjuntoDeModulo.ArchivoUrl))];
    }

    private sealed class AdjuntoDeModulo
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public Guid TenantId { get; set; }
        public string? ArchivoUrl { get; set; }
        public string? NombreArchivoOriginal { get; set; }
    }

    private string Ruta(string referencia) => Path.Combine(raiz, referencia);
    private Task Escribir(string referencia) => File.WriteAllTextAsync(Ruta(referencia), "contenido intacto");

    private static async Task<ContextoPrueba> CrearContexto(params string[] referencias)
    {
        var conexion = new SqliteConnection("Data Source=:memory:");
        await conexion.OpenAsync();
        var db = new ContextoPrueba(new DbContextOptionsBuilder<ContextoPrueba>()
            .UseSqlite(conexion, contextOwnsConnection: true).Options);
        await db.Database.EnsureCreatedAsync();
        foreach (var referencia in referencias)
        {
            var adjunto = new AdjuntoMensaje(Guid.NewGuid(), "documento", "application/pdf", 10, referencia);
            db.Adjuntos.Add(adjunto);
            db.Entry(adjunto).Property("TenantId").CurrentValue = Guid.NewGuid();
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return db;
    }

    private sealed class ContextoPrueba(DbContextOptions<ContextoPrueba> opciones) : DbContext(opciones)
    {
        public DbSet<AdjuntoMensaje> Adjuntos => Set<AdjuntoMensaje>();
        public DbSet<Documento> Documentos => Set<Documento>();
        public DbSet<AdjuntoDeModulo> AdjuntosDeModulo => Set<AdjuntoDeModulo>();
        public bool FallarGuardado { get; set; }
        public bool FallarConfirmacion { get; set; }
        protected override void OnConfiguring(DbContextOptionsBuilder opciones) => opciones.AddInterceptors(new FalloConfirmacion(this));
        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            foreach (var entrada in ChangeTracker.Entries<AdjuntoMensaje>().Where(e => e.State == EntityState.Modified))
                Assert.Equal(entrada.Entity.TenantId, AmbitoTenantExplicito.TenantIdActual);
            return FallarGuardado ? throw new DbUpdateException("Fallo de prueba") : base.SaveChangesAsync(cancellationToken);
        }
    }

    private sealed class RegistroAvisos : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Mensajes { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning) Mensajes.Add(formatter(state, exception));
        }
    }

    private sealed class FalloConfirmacion(ContextoPrueba db) : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default) => db.FallarConfirmacion
                ? throw new InvalidOperationException("Fallo después de COMMIT") : Task.CompletedTask;
    }

    public void Dispose() => Directory.Delete(raiz, recursive: true);
}
