using CaeManager.Application.Common;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.InformacionCentro;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Qué rechazo de la base traduce <c>CaeManagerDbContext.SaveChangesAsync</c> al conflicto de concurrencia de la publicación
/// de una versión de la Información del Centro (revisión Codex de la #543). El disparador de sustitución irreversible rechaza
/// con el mismo código (23514), restricción y texto tres infracciones; solo se traduce la carrera de dos publicaciones: el
/// rechazo lleva el nombre exacto del disparador como restricción y el texto propio de su <c>RAISE</c> con la versión, y el
/// lote que falló pasaba esa versión de publicada (lo que leyó) a sustituida. Reactivar una versión sustituida o cambiar su
/// fecha siguen siendo un error. No se mira el contexto de PL/pgSQL, que depende del idioma del servidor.
/// <para>
/// Los guardados van por el contexto real con un interceptor que lanza el rechazo antes de abrir la conexión, como en
/// <c>ConcurrenciaContextoTests</c>; con la base real lo comprueba <c>InformacionCentroBajoRuntimeTests</c> (integración, CI).
/// </para>
/// </summary>
public class SustitucionVersionInformacionCentroYaSustituidaTests
{
    private const string Disparador = "TR_VersionesInformacionCentro_SustitucionIrreversible";
    private const string DelDisparador =
        "PL/pgSQL function version_informacion_centro_sustitucion_irreversible() line 3 at RAISE";
    private const string DelDisparadorEnEspanol =
        "función PL/pgSQL version_informacion_centro_sustitucion_irreversible() en la línea 3 en RAISE";

    private static readonly Guid Tenant = Guid.NewGuid();

    private static string Mensaje(Guid version) =>
        $"La versión {version} de la Información del Centro ya está sustituida: ni vuelve a publicarse ni cambia su sustitución.";

    private static PostgresException Postgres(string sqlState, string mensaje, string? restriccion, string? donde = DelDisparador) =>
        new(mensaje, "ERROR", "ERROR", sqlState, where: donde, constraintName: restriccion);

    private static DbUpdateException Rechazo(Guid version, string? donde = DelDisparador) =>
        new("Fallo al guardar", Postgres(PostgresErrorCodes.CheckViolation, Mensaje(version), Disparador, donde));

    [Theory]
    [InlineData(DelDisparador)]
    // El contexto de PL/pgSQL con lc_messages en español, o sin contexto: no cuenta.
    [InlineData(DelDisparadorEnEspanol)]
    [InlineData(null)]
    public void El_23514_del_disparador_da_la_version_sea_cual_sea_el_idioma_del_servidor(string? donde)
    {
        var version = Guid.NewGuid();
        CaeManagerDbContext.VersionDelRechazoDeSustitucion(Rechazo(version, donde)).Should().Be(version);
    }

    [Fact]
    public void Los_nombres_y_el_texto_coinciden_con_los_de_la_migracion()
    {
        CaeManagerDbContext.DisparadorSustitucionIrreversibleInformacionCentro.Should().Be(Disparador);
        CaeManager.Migrations.PostgreSQL.Migrations.AnadeInformacionCentroConAcuse.SustitucionIrreversible
            .Should().Contain($"CONSTRAINT = '{CaeManagerDbContext.DisparadorSustitucionIrreversibleInformacionCentro}'")
            .And.Contain($"CREATE FUNCTION public.{CaeManagerDbContext.FuncionSustitucionIrreversibleInformacionCentro}()")
            .And.Contain(
                $"RAISE EXCEPTION '{CaeManagerDbContext.PrefijoRechazoVersionYaSustituida}%{CaeManagerDbContext.SufijoRechazoVersionYaSustituida}', OLD.\"Id\"");
    }

    public static TheoryData<string, string, string?> OtrosRechazos()
    {
        var mensaje = Mensaje(Guid.NewGuid());
        return new()
        {
            // Una restricción CHECK de la tabla de versiones.
            { PostgresErrorCodes.CheckViolation, "new row for relation \"VersionesInformacionCentro\" violates check constraint", "CK_VersionesInformacionCentro_SustituidaSegunEstado" },
            // El texto del disparador sin su nombre como restricción, con otro nombre o con otra caja: la comparación es exacta.
            { PostgresErrorCodes.CheckViolation, mensaje, null },
            { PostgresErrorCodes.CheckViolation, mensaje, "CK_VersionesInformacionCentro_Estado" },
            { PostgresErrorCodes.CheckViolation, mensaje, "TR_VersionesInformacionCentro_SustitucionIrreversible_Otra" },
            { PostgresErrorCodes.CheckViolation, mensaje, "tr_versionesinformacioncentro_sustitucionirreversible" },
            // El nombre del disparador con otro texto: sin versión, con una que no es un identificador o con texto de más.
            { PostgresErrorCodes.CheckViolation, "La versión ya está sustituida", Disparador },
            { PostgresErrorCodes.CheckViolation, Mensaje(Guid.Empty).Replace(Guid.Empty.ToString(), ""), Disparador },
            { PostgresErrorCodes.CheckViolation, Mensaje(Guid.Empty).Replace(Guid.Empty.ToString(), "12"), Disparador },
            { PostgresErrorCodes.CheckViolation, mensaje + " Otra frase.", Disparador },
            { PostgresErrorCodes.CheckViolation, "Aviso. " + mensaje, Disparador },
            // Mismo disparador y texto, otro código.
            { PostgresErrorCodes.UniqueViolation, mensaje, Disparador },
            { PostgresErrorCodes.InsufficientPrivilege, mensaje, Disparador },
            // La segunda publicación con el mismo número choca en el índice único: no es este rechazo.
            { PostgresErrorCodes.UniqueViolation, "duplicate key value violates unique constraint", "IX_VersionesInformacionCentro_UnaPublicadaPorDocumento" },
        };
    }

    [Theory]
    [MemberData(nameof(OtrosRechazos))]
    public void Otro_rechazo_no_da_version(string sqlState, string mensaje, string? restriccion) =>
        CaeManagerDbContext.VersionDelRechazoDeSustitucion(
                new DbUpdateException("Fallo al guardar", Postgres(sqlState, mensaje, restriccion)))
            .Should().BeNull();

    [Fact]
    public void Un_fallo_que_no_viene_de_PostgreSQL_no_da_version() =>
        CaeManagerDbContext.VersionDelRechazoDeSustitucion(new DbUpdateException("Fallo al guardar", new TimeoutException()))
            .Should().BeNull();

    /// <summary>La carrera: el lote sustituye la vigente que leyó y la base dice que otra publicación ya la sustituyó.</summary>
    [Theory]
    [InlineData(DelDisparador)]
    [InlineData(DelDisparadorEnEspanol)]
    [InlineData(null)]
    public async Task Sustituir_la_vigente_leida_que_otra_publicacion_ya_sustituyo_es_un_conflicto_de_concurrencia(string? donde)
    {
        var (contexto, interceptor) = Contexto();
        await using var _ = contexto;
        PrepararCarrera(contexto, interceptor, donde);

        var error = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => contexto.SaveChangesAsync());

        error.InnerException.Should().BeSameAs(interceptor.Rechazo);
        contexto.ChangeTracker.Entries()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .Should().BeEmpty("el lote rechazado no se reintenta en un guardado posterior del mismo contexto");
    }

    [Fact]
    public async Task El_aviso_del_conflicto_identifica_la_version_sin_registrar_el_mensaje_ni_el_contexto_de_PostgreSQL()
    {
        var registro = new RegistroQueCapturaTodo<CaeManagerDbContext>();
        using var fabrica = LoggerFactory.Create(b => b.AddProvider(new ProveedorDeAvisos(registro)));
        var (contexto, interceptor) = Contexto(fabrica);
        await using var _ = contexto;
        var versionId = PrepararCarrera(contexto, interceptor, DelDisparador);

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => contexto.SaveChangesAsync());

        registro.DebeEstarLimpioDeDatosPersonales(DelDisparador, Mensaje(versionId));
        var aviso = registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which;
        aviso.Contenido.Should().Contain($"CodigoSql={PostgresErrorCodes.CheckViolation}")
            .And.Contain($"Restriccion={Disparador}").And.Contain($"VersionId={versionId}");
    }

    /// <summary>
    /// Las otras dos infracciones del disparador parten de una versión que el lote leyó ya sustituida: reactivarla o cambiar
    /// su fecha no es la carrera de dos publicaciones y sigue siendo el error de la base, sin traducir.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reactivar_o_cambiar_la_fecha_de_una_version_sustituida_no_se_traduce(bool reactivar)
    {
        var (contexto, interceptor) = Contexto();
        await using var _ = contexto;
        var documento = Documento();
        var sustituida = documento.VersionVigente;
        documento.PublicarVersion(Archivo('b'), "Segunda", Guid.NewGuid(), DateTime.UtcNow, DateOnly.FromDateTime(DateTime.UtcNow));
        contexto.Attach(documento);
        var entrada = contexto.Entry(sustituida);
        if (reactivar)
        {
            entrada.Property(v => v.Estado).CurrentValue = EstadoVersionInformacionCentro.Publicada;
            entrada.Property(v => v.SustituidaEnUtc).CurrentValue = null;
        }
        else
            entrada.Property(v => v.SustituidaEnUtc).CurrentValue = DateTime.UtcNow.AddDays(-1);
        interceptor.Rechazo = Rechazo(sustituida.Id);

        var error = await Assert.ThrowsAsync<DbUpdateException>(() => contexto.SaveChangesAsync());

        error.Should().BeSameAs(interceptor.Rechazo);
    }

    /// <summary>El rechazo nombra otra versión que la que el lote sustituye: no es esta carrera.</summary>
    [Fact]
    public async Task Un_rechazo_de_otra_version_no_se_traduce()
    {
        var (contexto, interceptor) = Contexto();
        await using var _ = contexto;
        var documento = Documento();
        contexto.Attach(documento);
        documento.PublicarVersion(Archivo('b'), "Pierde", Guid.NewGuid(), DateTime.UtcNow, DateOnly.FromDateTime(DateTime.UtcNow));
        interceptor.Rechazo = Rechazo(Guid.NewGuid());

        (await Assert.ThrowsAsync<DbUpdateException>(() => contexto.SaveChangesAsync())).Should().BeSameAs(interceptor.Rechazo);
    }

    /// <summary>
    /// La traducción real encadenada con la compensación y el behavior (revisión Codex de la #543, hallazgo 6): el rechazo del
    /// disparador sale del contexto como conflicto de concurrencia, <see cref="ArchivosInformacionCentro.GuardarOBorrarAsync"/>
    /// comprueba que la versión nueva no está guardada y borra su PDF, y <see cref="ConcurrenciaBehavior{TRequest,TResponse}"/>
    /// responde Concurrencia.Conflicto. Sin la traducción, la excepción saldría sin convertir en un Result.
    /// </summary>
    [Fact]
    public async Task La_perdedora_por_el_contexto_real_es_un_conflicto_y_su_PDF_se_borra()
    {
        var (contexto, interceptor) = Contexto();
        await using var _ = contexto;
        var documento = Documento();
        contexto.Attach(documento);
        var leida = documento.VersionVigente;
        var almacen = new AlmacenEnMemoria();
        var repositorio = new RepositorioSinLaVersion();
        var archivo = new VersionInformacionCentro.ArchivoPublicado(almacen.Guardar(), "v2.pdf", new string('b', 64));
        var nueva = documento.PublicarVersion(archivo, "Pierde", Guid.NewGuid(), DateTime.UtcNow, DateOnly.FromDateTime(DateTime.UtcNow));
        interceptor.Rechazo = Rechazo(leida.Id);

        var resultado = await new ConcurrenciaBehavior<string, Result<Guid>>().Handle("publicar", async ct =>
        {
            await ArchivosInformacionCentro.GuardarOBorrarAsync(
                contexto, repositorio, nueva.Id, documento.CentroId, almacen, archivo, NullLogger.Instance, ct);
            return Result.Exito(nueva.Id);
        }, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        almacen.Claves.Should().BeEmpty("el PDF de la perdedora, que no llegó a guardarse, se borra");
        repositorio.Comprobadas.Should().Equal([nueva.Id]);
    }

    private static Guid PrepararCarrera(CaeManagerDbContext contexto, RechazoAlGuardar interceptor, string? donde)
    {
        var documento = Documento();
        contexto.Attach(documento);
        var leida = documento.VersionVigente;
        documento.PublicarVersion(Archivo('b'), "Pierde", Guid.NewGuid(), DateTime.UtcNow, DateOnly.FromDateTime(DateTime.UtcNow));
        interceptor.Rechazo = Rechazo(leida.Id, donde);
        return leida.Id;
    }

    private sealed class ProveedorDeAvisos(ILogger registro) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) =>
            categoryName == typeof(CaeManagerDbContext).FullName ? registro : NullLogger.Instance;

        public void Dispose() { }
    }

    private static (CaeManagerDbContext, RechazoAlGuardar) Contexto(ILoggerFactory? fabrica = null)
    {
        var interceptor = new RechazoAlGuardar();
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql("Host=localhost;Database=no_se_abre;Username=no_se_usa")
            .UseLoggerFactory(fabrica)
            .AddInterceptors(interceptor).Options;
        return (new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), new TenantActualAmbiental { TenantId = Tenant }),
            interceptor);
    }

    private static VersionInformacionCentro.ArchivoPublicado Archivo(char huella) =>
        new($"{Tenant:N}/{huella}.pdf", $"{huella}.pdf", new string(huella, 64));

    private static DocumentoInformacionCentro Documento() =>
        DocumentoInformacionCentro.Publicar(Guid.NewGuid(), "Normas", TipoInformacionCentro.InformacionRiesgos,
            ModalidadAcuseInformacion.Leido, Archivo('a'), Guid.NewGuid(), DateTime.UtcNow, DateOnly.FromDateTime(DateTime.UtcNow));

    private sealed class RechazoAlGuardar : SaveChangesInterceptor
    {
        public DbUpdateException? Rechazo { get; set; }

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) =>
            throw Rechazo!;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            throw Rechazo!;
    }

    private sealed class AlmacenEnMemoria : IFileStorageService
    {
        public HashSet<string> Claves { get; } = [];

        public string Guardar()
        {
            var clave = $"{Tenant:N}/{Guid.NewGuid():N}.pdf";
            Claves.Add(clave);
            return clave;
        }

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            Task.FromResult(Guardar());

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default)
        {
            Claves.Remove(identificador);
            return Task.CompletedTask;
        }
    }

    private sealed class RepositorioSinLaVersion : IDocumentoInformacionCentroRepository
    {
        public List<Guid> Comprobadas { get; } = [];

        public Task<DocumentoInformacionCentro?> ObtenerConVersionesAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool?> VersionGuardadaAsync(Guid versionId, Guid centroId, CancellationToken cancellationToken = default)
        {
            Comprobadas.Add(versionId);
            return Task.FromResult<bool?>(false);
        }

        public void Agregar(DocumentoInformacionCentro documento) => throw new NotSupportedException();
    }
}
