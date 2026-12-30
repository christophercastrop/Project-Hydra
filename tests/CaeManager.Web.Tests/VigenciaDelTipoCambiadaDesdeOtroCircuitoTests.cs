using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Documentos.Acreditacion;
using CaeManager.Application.Documentos.Commands.AplicarDeteccionIaDocumento;
using CaeManager.Application.Documentos.Commands.CorregirRevisionIaDocumento;
using CaeManager.Application.Documentos.Commands.CrearDocumento;
using CaeManager.Application.Documentos.Commands.RenovarDocumento;
using CaeManager.Application.Gestiones;
using CaeManager.Application.Plantillas.Commands.GenerarDocumentoIndividual;
using CaeManager.Application.Trabajadores.Deteccion;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Plantillas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// El vencimiento automático se calcula con el plazo que tiene el tipo cuando el comando lo lee. El contexto vive lo que el
/// circuito, así que en cada caso el tipo ya está leído, otro circuito le cambia el plazo y el primero ejecuta sin recargar.
/// Vive aquí porque necesita el <see cref="CaeManagerDbContext"/> real.
/// </summary>
public class VigenciaDelTipoCambiadaDesdeOtroCircuitoTests : IAsyncLifetime
{
    private const int MesesAntes = 12;
    private const int MesesAhora = 3;
    private static readonly byte[] Pdf = "%PDF-1.7 demo"u8.ToArray();

    // Sin claves ajenas: solo se crean las tablas que leen o escriben los comandos.
    private readonly SqliteConnection _conexion = new("Data Source=:memory:;Foreign Keys=False");
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly DateOnly _emision = DiaDeNegocio.Hoy().AddMonths(-1);
    private Guid _tipo;
    private Guid _trabajador;

    public async Task InitializeAsync()
    {
        await _conexion.OpenAsync();
        // La usa una restricción de Documentos; es de PostgreSQL.
        _conexion.CreateFunction("num_nonnulls", (object?[] valores) => valores.Count(v => v is not null and not DBNull), isDeterministic: true);
        await using var contexto = CrearContexto();
        var guion = contexto.Database.GenerateCreateScript();
        foreach (var tabla in new[] { "TiposDocumento", "Documentos", "Trabajadores" })
        {
            var inicio = guion.IndexOf($"CREATE TABLE \"{tabla}\"", StringComparison.Ordinal);
            inicio.Should().BeGreaterThanOrEqualTo(0, $"el guion generado debe incluir la tabla {tabla}");
            await contexto.Database.ExecuteSqlRawAsync(guion[inicio..(guion.IndexOf("\n);", inicio, StringComparison.Ordinal) + 3)]);
        }

        var tipo = new TipoDocumento(
            "Formación", MesesAntes, aplicaVencimientoAutomatico: true, 1, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Ana", "Demo", "12345678Z");
        contexto.AddRange(tipo, trabajador);
        await contexto.SaveChangesAsync();
        (_tipo, _trabajador) = (tipo.Id, trabajador.Id);
    }

    public async Task DisposeAsync() => await _conexion.DisposeAsync();

    [Fact]
    public async Task El_alta_usa_el_plazo_que_tiene_el_tipo_al_ejecutarse()
    {
        await using var circuito = CrearContexto();
        (await VencimientoAsync(await CrearAsync(circuito))).Should().Be(_emision.AddMonths(MesesAntes), "control: el plazo de entonces");

        await CambiarElPlazoConElTipoYaLeidoAsync(circuito);

        (await VencimientoAsync(await CrearAsync(circuito))).Should().Be(_emision.AddMonths(MesesAhora));
    }

    [Theory]
    [InlineData("renovado.pdf")] // archivo nuevo: nace otro Documento
    [InlineData(null)] // solo fechas: se corrige el mismo registro
    public async Task La_renovacion_usa_el_plazo_que_tiene_el_tipo_al_ejecutarse(string? archivo)
    {
        await using var circuito = CrearContexto();
        var documento = await CrearAsync(circuito);
        var version = (await circuito.Documentos.SingleAsync(d => d.Id == documento)).Version;
        await CambiarElPlazoConElTipoYaLeidoAsync(circuito);
        var emision = _emision.AddDays(1);

        var resultado = await new RenovarDocumentoCommandHandler(
                new DocumentoRepository(circuito), circuito, Doble.De<IAlcanceDatosService>(), circuito,
                Doble.De<ITrabajoAnalisisDocumentoRepository>(), Doble.De<ICurrentUserService>(),
                Doble.De<IAcreditacionDocumentoPlataformaRepository>(
                    ("ObtenerPorDocumentoIdAsync", Task.FromResult<IReadOnlyList<AcreditacionDocumentoPlataforma>>([]))),
                Doble.De<IAltaAcreditacionesPlataformaService>(), Doble.De<ISerializacionAltasAcreditacionEmpresa>(),
                Doble.De<IPublisher>(), circuito, Doble.De<IVerificadorArchivoAlmacenado>(),
                Doble.De<INacimientoGestionAutomaticaService>(), Actor(), Doble.De<IRelevoDeteccionTrabajadoresService>())
            .Handle(new RenovarDocumentoCommand(documento, emision, null, archivo, null, version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        (await VencimientoAsync(resultado.Valor)).Should().Be(emision.AddMonths(MesesAhora));
    }

    [Theory]
    [InlineData(true)] // aceptar la lectura
    [InlineData(false)] // corregirla a mano
    public async Task La_revision_de_una_lectura_usa_el_plazo_que_tiene_el_tipo_al_ejecutarse(bool aceptar)
    {
        await using var circuito = CrearContexto();
        var documento = await CrearAsync(circuito);
        await CambiarElPlazoConElTipoYaLeidoAsync(circuito);
        var emision = _emision.AddDays(1);
        var revision = RevisionIaDocumento.Crear(documento, 99, "Formación", emision, null, true, "Fecha distinta");
        var revisiones = Doble.De<IRevisionIaDocumentoRepository>(("ObtenerPorIdAsync", Task.FromResult<RevisionIaDocumento?>(revision)));
        var usuario = Doble.De<ICurrentUserService>(("ObtenerUsuarioActualIdAsync", Task.FromResult<Guid?>(Guid.NewGuid())));

        var resultado = aceptar
            ? await new AplicarDeteccionIaDocumentoCommandHandler(
                    revisiones, new DocumentoRepository(circuito), Doble.De<IAprobacionDocumentoRepository>(),
                    Doble.De<IAuditoriaExtraccionIaRepository>(), circuito, Doble.De<IAlcanceDatosService>(), usuario,
                    Doble.De<IFileStorageService>(), Doble.De<IPublisher>(), circuito)
                .Handle(new AplicarDeteccionIaDocumentoCommand(revision.Id), CancellationToken.None)
            : await new CorregirRevisionIaDocumentoCommandHandler(
                    revisiones, new DocumentoRepository(circuito), Doble.De<IAprobacionDocumentoRepository>(),
                    Doble.De<IAuditoriaExtraccionIaRepository>(), circuito, Doble.De<IAlcanceDatosService>(), usuario,
                    Doble.De<IPublisher>(), circuito)
                .Handle(new CorregirRevisionIaDocumentoCommand(revision.Id, emision), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        (await VencimientoAsync(documento)).Should().Be(emision.AddMonths(MesesAhora));
    }

    [Fact]
    public async Task El_documento_generado_desde_una_plantilla_usa_el_plazo_que_tiene_el_tipo_al_ejecutarse()
    {
        await using var circuito = CrearContexto();
        await CrearAsync(circuito);
        await CambiarElPlazoConElTipoYaLeidoAsync(circuito);
        var plantilla = new PlantillaDocumento(
            OrigenPlantilla.Externa, "Ficha", AmbitoAplicacion.Trabajador, FormatoOrigenPlantilla.PdfVisual, _tipo);
        var version = new PlantillaDocumentoVersion(plantilla.Id, 1, "plantilla.pdf", new string('a', 64));
        version.EstablecerElementos(
            [new PlantillaElemento(version.Id, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, "Campo", FuenteDatoPlantilla.Constante, "x")]);
        version.Confirmar(Guid.NewGuid(), DateTime.UtcNow);

        var resultado = await new GenerarDocumentoIndividualCommandHandler(
                Doble.De<IPlantillaDocumentoVersionRepository>(("ObtenerPorIdAsync", Task.FromResult<PlantillaDocumentoVersion?>(version))),
                Doble.De<IPlantillaDocumentoRepository>(("ObtenerPorIdAsync", Task.FromResult<PlantillaDocumento?>(plantilla))),
                new DocumentoRepository(circuito), Doble.De<IDocumentoGeneradoRepository>(), circuito, circuito, circuito, circuito, circuito,
                Doble.De<IRellenadorPlantillaPdfService>(("RellenarAsync", Task.FromResult(Result.Exito(new ResultadoRellenoPlantilla(Pdf, []))))),
                Doble.De<IFileStorageService>(
                    ("AbrirAsync", Task.FromResult<Stream>(new MemoryStream(Pdf))), ("GuardarAsync", Task.FromResult("generado.pdf"))),
                Doble.De<ICurrentUserService>(("ObtenerUsuarioActualIdAsync", Task.FromResult<Guid?>(Guid.NewGuid()))),
                Doble.De<IAlcanceDatosService>(), Doble.De<IAsignacionRepository>(), Doble.De<ISerializacionAltasAcreditacionEmpresa>(),
                Doble.De<IAltaAcreditacionesPlataformaService>(), circuito, Doble.De<INacimientoGestionAutomaticaService>(),
                NullLogger<GenerarDocumentoIndividualCommandHandler>.Instance, Actor())
            .Handle(new GenerarDocumentoIndividualCommand(version.Id, _trabajador), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        await using var otro = CrearContexto();
        var generado = await otro.Documentos.SingleAsync(d => d.Id == resultado.Valor.DocumentoId);
        generado.FechaVencimiento.Should().Be(generado.FechaEmision.AddMonths(MesesAhora));
    }

    private async Task<Guid> CrearAsync(CaeManagerDbContext circuito)
    {
        var resultado = await new CrearDocumentoCommandHandler(
                new DocumentoRepository(circuito), circuito, circuito, circuito, circuito, circuito, circuito,
                Doble.De<ITrabajoAnalisisDocumentoRepository>(), Doble.De<ICurrentUserService>(),
                Doble.De<IAltaAcreditacionesPlataformaService>(), Doble.De<IPublisher>(), Doble.De<IAlcanceDatosService>(),
                Doble.De<IVerificadorArchivoAlmacenado>(), Doble.De<ISerializacionAltasAcreditacionEmpresa>(),
                Doble.De<INacimientoGestionAutomaticaService>(), Actor(), new TransaccionDeComando(circuito))
            .Handle(new CrearDocumentoCommand(_trabajador, null, null, null, null, _tipo, _emision, null, "documento.pdf", null), CancellationToken.None);
        resultado.EsExitoso.Should().BeTrue();
        return resultado.Valor;
    }

    /// <summary>El circuito deja leído el tipo con el plazo de entonces y otro lo cambia: cada comando parte de aquí.</summary>
    private async Task CambiarElPlazoConElTipoYaLeidoAsync(CaeManagerDbContext circuito)
    {
        var leido = await circuito.TiposDocumento.SingleAsync(t => t.Id == _tipo);
        (circuito.Entry(leido).State, leido.VigenciaMeses).Should().Be((EntityState.Unchanged, MesesAntes));

        await using var otro = CrearContexto();
        var tipo = await otro.TiposDocumento.SingleAsync(t => t.Id == _tipo);
        tipo.Actualizar(
            tipo.Nombre, MesesAhora, tipo.AplicaVencimientoAutomatico, tipo.Orden, tipo.Requerido, tipo.Naturaleza,
            tipo.Notas, tipo.Descripcion, tipo.CriteriosValidacion, tipo.SeSolicitaA, tipo.Observaciones);
        await otro.SaveChangesAsync();
    }

    /// <summary>Lo guardado, leído desde un contexto nuevo.</summary>
    private async Task<DateOnly?> VencimientoAsync(Guid documentoId)
    {
        await using var otro = CrearContexto();
        return (await otro.Documentos.SingleAsync(d => d.Id == documentoId)).FechaVencimiento;
    }

    private static IActorAuditoria Actor() =>
        Doble.De<IActorAuditoria>(("ObtenerAsync", Task.FromResult(ActorAuditoria.Normal(Guid.NewGuid()))));

    private CaeManagerDbContext CrearContexto()
    {
        var tenant = new TenantActualAmbiental { TenantId = _tenant };
        return new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>().UseSqlite(_conexion).AddInterceptors(new TenantSelladoInterceptor(tenant)).Options,
            new EphemeralDataProtectionProvider(), tenant);
    }

    /// <summary>
    /// Los colaboradores que no intervienen en la vigencia: un permiso o una comprobación responden que sí, y lo demás, el
    /// valor vacío de su tipo salvo que el caso diga otra cosa.
    /// </summary>
    public class Doble : DispatchProxy
    {
        private Dictionary<string, object> _respuestas = [];

        public static T De<T>(params (string Metodo, object Respuesta)[] respuestas) where T : class
        {
            var doble = Create<T, Doble>();
            ((Doble)(object)doble)._respuestas = respuestas.ToDictionary(r => r.Metodo, r => r.Respuesta);
            return doble;
        }

        protected override object? Invoke(MethodInfo? metodo, object?[]? argumentos)
        {
            if (_respuestas.TryGetValue(metodo!.Name, out var respuesta))
                return respuesta;
            if (metodo.ReturnType == typeof(Task<bool>))
                return Task.FromResult(true);
            if (metodo.ReturnType == typeof(Task))
                return Task.CompletedTask;
            if (metodo.ReturnType is { IsGenericType: true } tipo && tipo.GetGenericTypeDefinition() == typeof(Task<>))
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(tipo.GenericTypeArguments).Invoke(null, [null]);
            return null;
        }
    }
}
