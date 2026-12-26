using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Documentos.Commands.AplicarDeteccionIaDocumento;
using CaeManager.Application.Documentos.Commands.CorregirRevisionIaDocumento;
using CaeManager.Application.Documentos.Commands.ResolverRevisionIaDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static CaeManager.Web.Tests.VigenciaDelTipoCambiadaDesdeOtroCircuitoTests;

namespace CaeManager.Web.Tests;

/// <summary>
/// Aceptar, corregir o descartar una lectura solo vale si la lectura y el Documento siguen siendo los que la persona tenía
/// delante. El contexto vive lo que el circuito: otro circuito guarda entre lo que se
/// enseñó y la decisión. Vive aquí porque necesita el <see cref="CaeManagerDbContext"/> real.
/// </summary>
public class DecisionSobreUnaLecturaDesdeOtroCircuitoTests : IAsyncLifetime
{
    private static readonly DateOnly Emision = DiaDeNegocio.Hoy().AddMonths(-2);
    private static readonly DateOnly Leida = Emision.AddDays(3);
    private static readonly DateOnly CorregidaPorOtra = Emision.AddDays(10);

    // Sin claves ajenas: solo se crean las tablas que leen o escriben los comandos.
    private readonly SqliteConnection _conexion = new("Data Source=:memory:;Foreign Keys=False");
    private readonly Guid _tenant = Guid.NewGuid();
    private Guid _documento;
    private Guid _revision;

    public async Task InitializeAsync()
    {
        await _conexion.OpenAsync();
        // La usa una restricción de Documentos; es de PostgreSQL.
        _conexion.CreateFunction("num_nonnulls", (object?[] valores) => valores.Count(v => v is not null and not DBNull), isDeterministic: true);
        await using var contexto = CrearContexto();
        var guion = contexto.Database.GenerateCreateScript();
        foreach (var tabla in new[] { "TiposDocumento", "Documentos", "RevisionesIaDocumento" })
        {
            var inicio = guion.IndexOf($"CREATE TABLE \"{tabla}\"", StringComparison.Ordinal);
            inicio.Should().BeGreaterThanOrEqualTo(0, $"el guion generado debe incluir la tabla {tabla}");
            await contexto.Database.ExecuteSqlRawAsync(guion[inicio..(guion.IndexOf("\n);", inicio, StringComparison.Ordinal) + 3)]);
        }

        var tipo = new TipoDocumento("Formación", 12, aplicaVencimientoAutomatico: true, 1, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
        var documento = Documento.DeTrabajador(
            Guid.NewGuid(), tipo.Id, Emision, VigenciaDocumento.VenceEl(Emision.AddMonths(12)), "documento.pdf");
        var revision = RevisionIaDocumento.Crear(documento.Id, 99, "Formación", Leida, null, true, "Fecha distinta");
        contexto.AddRange(tipo, documento, revision);
        await contexto.SaveChangesAsync();
        (_documento, _revision) = (documento.Id, revision.Id);
    }

    public async Task DisposeAsync() => await _conexion.DisposeAsync();

    [Theory]
    [InlineData("aceptar")]
    [InlineData("corregir")]
    [InlineData("descartar")]
    public async Task No_decide_si_otra_persona_corrigio_las_fechas_despues_de_ensenarse(string decision)
    {
        await using var circuito = CrearContexto();
        var mostrada = await MostrarAsync();
        await CorregirElDocumentoEnOtroCircuitoAsync();

        var resultado = await DecidirAsync(circuito, decision, mostrada);

        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await GuardadoAsync()).Should().Be((CorregidaPorOtra, false), "la corrección sigue y la lectura queda por decidir");
    }

    public static TheoryData<string, bool, bool> LecturasQueCambian
    {
        get
        {
            var casos = new TheoryData<string, bool, bool>();
            foreach (var decision in new[] { "aceptar", "corregir", "descartar" })
                foreach (var conFecha in new[] { true, false })
                    foreach (var yaLeida in new[] { true, false })
                        casos.Add(decision, conFecha, yaLeida);
            return casos;
        }
    }

    /// <summary><paramref name="yaLeida"/>: el circuito ya rastreaba la revisión de una decisión anterior.</summary>
    [Theory]
    [MemberData(nameof(LecturasQueCambian))]
    public async Task No_decide_sobre_una_lectura_que_ya_es_otra(string decision, bool conFecha, bool yaLeida)
    {
        await using var circuito = CrearContexto();
        if (yaLeida) await circuito.RevisionesIaDocumento.SingleAsync();
        var mostrada = await MostrarAsync();
        await CambiarLaLecturaEnOtroCircuitoAsync(conFecha ? Leida.AddDays(-1) : null);

        var resultado = await DecidirAsync(circuito, decision, mostrada);

        resultado.Error.Codigo.Should().Be(CodigosRevisionIa.CodigoLecturaModificada);
        (await GuardadoAsync()).Should().Be((Emision, false));
    }

    /// <summary>Tras el aviso se vuelve a leer la cola: decidir mirando lo de ahora no puede seguir fallando.</summary>
    [Theory]
    [InlineData("aceptar")]
    [InlineData("corregir")]
    [InlineData("descartar")]
    public async Task Con_lo_de_ahora_delante_se_decide_aunque_el_circuito_tuviera_leido_lo_de_antes(string decision)
    {
        await using var circuito = CrearContexto();
        await circuito.Documentos.SingleAsync();
        await circuito.RevisionesIaDocumento.SingleAsync();
        await CorregirElDocumentoEnOtroCircuitoAsync();
        await CambiarLaLecturaEnOtroCircuitoAsync(Leida.AddDays(-1));

        var resultado = await DecidirAsync(circuito, decision, await MostrarAsync());

        resultado.EsExitoso.Should().BeTrue();
        (await GuardadoAsync()).Should().Be((decision switch
        {
            "aceptar" => Leida.AddDays(-1),
            "corregir" => Leida,
            _ => CorregidaPorOtra
        }, true));
    }

    [Fact]
    public async Task La_lectura_de_un_Documento_ya_sustituido_se_puede_descartar()
    {
        await using (var otro = CrearContexto())
        {
            var anterior = await otro.Documentos.SingleAsync();
            var nuevo = Documento.DeTrabajador(anterior.TrabajadorId!.Value, anterior.TipoDocumentoId, CorregidaPorOtra,
                VigenciaDocumento.VenceEl(CorregidaPorOtra.AddMonths(12)), "nuevo.pdf");
            otro.Add(nuevo);
            anterior.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
            await otro.SaveChangesAsync();
        }

        await using var circuito = CrearContexto();
        var resultado = await DecidirAsync(circuito, "descartar", await MostrarAsync());

        resultado.EsExitoso.Should().BeTrue();
        (await GuardadoAsync()).Should().Be((Emision, true));
    }

    /// <summary>Lo que enseña la cola de Revisión IA: una proyección, no las entidades que rastrea el circuito.</summary>
    private async Task<VersionLecturaIa> MostrarAsync()
    {
        await using var otro = CrearContexto();
        var documento = await otro.Documentos.SingleAsync(d => d.Id == _documento);
        var revision = await otro.RevisionesIaDocumento.SingleAsync();
        return new(revision.Motivo, revision.FechaEmisionDetectada, revision.FechaVencimientoDetectada, documento.Version);
    }

    private async Task CorregirElDocumentoEnOtroCircuitoAsync()
    {
        await using var otro = CrearContexto();
        (await otro.Documentos.SingleAsync()).CorregirVigencia(
            CorregidaPorOtra, VigenciaDocumento.VenceEl(CorregidaPorOtra.AddMonths(12)));
        await otro.SaveChangesAsync();
    }

    private async Task CambiarLaLecturaEnOtroCircuitoAsync(DateOnly? emisionLeida)
    {
        await using var otro = CrearContexto();
        (await otro.RevisionesIaDocumento.SingleAsync()).ActualizarLecturaOficial("Sin incidencias", emisionLeida);
        await otro.SaveChangesAsync();
    }

    private async Task<Result> DecidirAsync(CaeManagerDbContext circuito, string decision, VersionLecturaIa mostrada)
    {
        var usuario = Doble.De<ICurrentUserService>(("ObtenerUsuarioActualIdAsync", Task.FromResult<Guid?>(Guid.NewGuid())));
        var revisiones = new RevisionIaDocumentoRepository(circuito);
        var documentos = new DocumentoRepository(circuito);
        var aprobaciones = Doble.De<IAprobacionDocumentoRepository>();
        var auditorias = Doble.De<IAuditoriaExtraccionIaRepository>();
        var alcance = Doble.De<IAlcanceDatosService>();
        return decision switch
        {
            "aceptar" => await new AplicarDeteccionIaDocumentoCommandHandler(
                    revisiones, documentos, aprobaciones, auditorias, circuito, alcance, usuario,
                    Doble.De<IFileStorageService>(), Doble.De<IPublisher>(), circuito)
                .Handle(new AplicarDeteccionIaDocumentoCommand(_revision, VersionMostrada: mostrada), CancellationToken.None),
            "corregir" => await new CorregirRevisionIaDocumentoCommandHandler(
                    revisiones, documentos, aprobaciones, auditorias, circuito, alcance, usuario, Doble.De<IPublisher>(), circuito)
                .Handle(new CorregirRevisionIaDocumentoCommand(_revision, Leida, mostrada), CancellationToken.None),
            _ => await new ResolverRevisionIaDocumentoCommandHandler(
                    revisiones, aprobaciones, auditorias, circuito, alcance, usuario, circuito)
                .Handle(new ResolverRevisionIaDocumentoCommand(_revision, mostrada), CancellationToken.None),
        };
    }

    /// <summary>Lo guardado, leído desde un contexto nuevo.</summary>
    private async Task<(DateOnly Emision, bool Resuelta)> GuardadoAsync()
    {
        await using var otro = CrearContexto();
        return ((await otro.Documentos.SingleAsync(d => d.Id == _documento)).FechaEmision,
            (await otro.RevisionesIaDocumento.SingleAsync()).Resuelta);
    }

    private CaeManagerDbContext CrearContexto()
    {
        var tenant = new TenantActualAmbiental { TenantId = _tenant };
        return new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>().UseSqlite(_conexion)
                .AddInterceptors(new TenantSelladoInterceptor(tenant), new ConcurrenciaOptimistaInterceptor()).Options,
            new EphemeralDataProtectionProvider(), tenant);
    }
}
