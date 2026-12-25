using CaeManager.Application.Plantillas.Commands.GenerarDocumentoIndividual;
using CaeManager.Application.Plantillas.Commands.ProcesarItemLoteGeneracion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Plantillas;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Plantillas;

/// <summary>
/// La generación en lote se ejecuta ítem a ítem dentro del circuito que la pide (ADR-010 § 2.6), y dos pestañas pueden
/// tener abierto el mismo lote. <see cref="ProcesarItemLoteGeneracionCommandHandler"/> bloquea la fila del lote, relee el
/// ítem y genera en la misma transacción: el segundo circuito espera, lo ve ya procesado y no genera otro documento. El
/// token de <see cref="IVersionable"/> del ítem sigue ahí para cualquier otro guardado que no pase por ese bloqueo.
///
/// El handler se invoca directamente, sin MediatR ni sus behaviors: lo que se prueba es la base de datos.
/// </summary>
public class ProcesarItemLoteGeneracionConcurrenciaTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly TenantActualAmbiental _tenantActual = new() { TenantId = Guid.NewGuid() };
    private Guid _itemId;

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();

        var tipoDocumento = new TipoDocumento(
            "Ficha de riesgos", null, false, 1, AmbitoAplicacion.Trabajador);
        contexto.TiposDocumento.Add(tipoDocumento);
        var plantilla = new PlantillaDocumento(
            OrigenPlantilla.Externa, "Ficha de riesgos", AmbitoAplicacion.Trabajador,
            FormatoOrigenPlantilla.PdfVisual, tipoDocumento.Id);
        contexto.PlantillasDocumento.Add(plantilla);
        var version = new PlantillaDocumentoVersion(plantilla.Id, 1, "original.pdf", new string('a', 64));
        contexto.PlantillasDocumentoVersion.Add(version);
        await contexto.SaveChangesAsync();

        // Dos ítems anunciados y uno creado: el lote sigue en progreso después de procesarlo.
        var lote = new LoteGeneracionDocumento(version.Id, 2, Guid.NewGuid(), DateTime.UtcNow);
        contexto.LotesGeneracionDocumento.Add(lote);
        var item = new ItemGeneracionDocumento(lote.Id, Guid.NewGuid());
        contexto.ItemsGeneracionDocumento.Add(item);
        await contexto.SaveChangesAsync();

        _itemId = item.Id;
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task Un_item_leido_pendiente_y_ya_generado_por_otro_circuito_no_se_genera_otra_vez()
    {
        await using var contextoA = CrearContexto();
        await using var contextoB = CrearContexto();

        // Las dos pestañas leen el ítem Pendiente antes de que ninguna lo procese: cada contexto se queda con esa copia.
        await contextoA.ItemsGeneracionDocumento.FirstAsync(i => i.Id == _itemId);
        await contextoB.ItemsGeneracionDocumento.FirstAsync(i => i.Id == _itemId);
        var (generacionA, generacionB) = (new MediatorFalso(), new MediatorFalso());

        var resultadoA = await ConstruirHandler(contextoA, generacionA).Handle(new ProcesarItemLoteGeneracionCommand(_itemId), CancellationToken.None);
        var resultadoB = await ConstruirHandler(contextoB, generacionB).Handle(new ProcesarItemLoteGeneracionCommand(_itemId), CancellationToken.None);

        resultadoA.EsExitoso.Should().BeTrue();
        resultadoB.EsFallido.Should().BeTrue();
        resultadoB.Error.Codigo.Should().Be("Plantilla.ItemYaProcesado");
        generacionB.Generaciones.Should().Be(0, "el documento de ese ítem ya existe");
        await ComprobarUnSoloDocumentoAsync();
    }

    [Fact]
    public async Task Dos_circuitos_que_procesan_a_la_vez_el_mismo_item_generan_un_solo_documento()
    {
        await using var contextoA = CrearContexto();
        await using var contextoB = CrearContexto();
        var bEmpezado = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // A se queda dentro de la generación, con el lote bloqueado, hasta que B lleva un rato intentando lo mismo.
        var generacionA = new MediatorFalso
        {
            AntesDeResponder = async () =>
            {
                bEmpezado.SetResult();
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
        };
        var generacionB = new MediatorFalso();

        var procesarA = ConstruirHandler(contextoA, generacionA).Handle(new ProcesarItemLoteGeneracionCommand(_itemId), CancellationToken.None);
        await bEmpezado.Task;
        var procesarB = ConstruirHandler(contextoB, generacionB).Handle(new ProcesarItemLoteGeneracionCommand(_itemId), CancellationToken.None);
        var resultados = await Task.WhenAll(procesarA, procesarB);

        resultados[0].EsExitoso.Should().BeTrue();
        resultados[1].Error.Codigo.Should().Be("Plantilla.ItemYaProcesado");
        (generacionA.Generaciones + generacionB.Generaciones).Should().Be(1);
        await ComprobarUnSoloDocumentoAsync();
    }

    [Fact]
    public async Task Si_el_item_no_se_llega_a_guardar_tampoco_queda_lo_que_guardo_la_generacion()
    {
        await using var contexto = CrearContexto();
        // La generación guarda en la misma base, como la real, y la operación se corta antes de marcar el ítem.
        var generacion = new MediatorFalso
        {
            AntesDeResponder = async () =>
            {
                contexto.TiposDocumento.Add(new TipoDocumento("Guardado por la generación", null, false, 1, AmbitoAplicacion.Trabajador));
                await contexto.SaveChangesAsync();
                throw new InvalidOperationException("Corte simulado.");
            }
        };

        var procesar = () => ConstruirHandler(contexto, generacion).Handle(new ProcesarItemLoteGeneracionCommand(_itemId), CancellationToken.None);

        await procesar.Should().ThrowAsync<InvalidOperationException>().WithMessage("Corte simulado.");
        await using var verificacion = CrearContexto();
        (await verificacion.TiposDocumento.AnyAsync(t => t.Nombre == "Guardado por la generación")).Should().BeFalse();
        (await verificacion.ItemsGeneracionDocumento.SingleAsync(i => i.Id == _itemId)).Estado.Should().Be(EstadoItemGeneracion.Pendiente);
    }

    [Fact]
    public async Task Dos_guardados_del_mismo_item_sin_el_bloqueo_del_lote_no_se_pisan_en_silencio()
    {
        await using var contextoA = CrearContexto();
        await using var contextoB = CrearContexto();
        (await contextoA.ItemsGeneracionDocumento.SingleAsync(i => i.Id == _itemId)).MarcarCompletado(Guid.NewGuid());
        (await contextoB.ItemsGeneracionDocumento.SingleAsync(i => i.Id == _itemId)).MarcarCompletado(Guid.NewGuid());
        await contextoA.SaveChangesAsync();

        var guardarB = () => contextoB.SaveChangesAsync();

        await guardarB.Should().ThrowAsync<DbUpdateConcurrencyException>();
    }

    private async Task ComprobarUnSoloDocumentoAsync()
    {
        await using var verificacion = CrearContexto();
        var item = await verificacion.ItemsGeneracionDocumento.FirstAsync(i => i.Id == _itemId);
        item.Estado.Should().Be(EstadoItemGeneracion.Completado);
        (await verificacion.LotesGeneracionDocumento.Where(l => l.Id == item.LoteGeneracionDocumentoId).Select(l => l.ItemsCompletados).SingleAsync())
            .Should().Be(1, "el lote cuenta el ítem una vez");
    }

    private static ProcesarItemLoteGeneracionCommandHandler ConstruirHandler(CaeManagerDbContext contexto, MediatorFalso generacion) =>
        new(
            new ItemGeneracionDocumentoRepository(contexto), new LoteGeneracionDocumentoRepository(contexto),
            // Con acceso total: aquí se prueba la concurrencia, no la Asignación de Cartera (eso, en los unitarios).
            contexto, contexto, contexto, new AlcanceDatosServiceFalso(), generacion, new TransaccionDeComando(contexto), contexto);

    private CaeManagerDbContext CrearContexto()
    {
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(_tenantActual), new ConcurrenciaOptimistaInterceptor())
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), _tenantActual);
    }

    /// <summary>IMediator mínimo: solo el Send genérico que usa ProcesarItemLoteGeneracionCommandHandler.</summary>
    private sealed class MediatorFalso : IMediator
    {
        public int Generaciones { get; private set; }

        public Func<Task>? AntesDeResponder { get; init; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Generaciones++;
            if (AntesDeResponder is not null)
                await AntesDeResponder();
            return (TResponse)(object)Result.Exito(new GenerarDocumentoIndividualResultadoDto(Guid.NewGuid(), Guid.NewGuid(), []));
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            Task.CompletedTask;

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("MediatorFalso no soporta streams.");

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("MediatorFalso no soporta streams.");

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
}
