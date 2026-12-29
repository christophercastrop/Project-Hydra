using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Plantillas.Commands.AgregarVersionPlantilla;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Plantillas;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Plantillas;

/// <summary>El archivo de una versión de plantilla solo se retira si la base no guardó esa versión.</summary>
public sealed class VersionPlantillaRespuestaPerdidaTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly TenantActualAmbiental _tenantActual = new() { TenantId = Guid.NewGuid() };
    private readonly Almacen _almacen;

    public VersionPlantillaRespuestaPerdidaTests() => _almacen = new(_tenantActual.TenantId!.Value);
    private Guid _plantillaId;

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();
        var tipo = new TipoDocumento("Ficha de riesgos", null, false, 1, AmbitoAplicacion.Trabajador);
        contexto.TiposDocumento.Add(tipo);
        var plantilla = new PlantillaDocumento(
            OrigenPlantilla.Externa, "Ficha de riesgos", AmbitoAplicacion.Trabajador, FormatoOrigenPlantilla.PdfVisual, tipo.Id);
        contexto.PlantillasDocumento.Add(plantilla);
        var version = new PlantillaDocumentoVersion(plantilla.Id, 1, "original.pdf", new string('a', 64));
        version.EstablecerElementos(
            [new PlantillaElemento(version.Id, TipoElementoPlantilla.Texto, 1, 10, 20, 100, 15, "CIF", FuenteDatoPlantilla.EmpresaCif)]);
        contexto.PlantillasDocumentoVersion.Add(version);
        await contexto.SaveChangesAsync();
        _plantillaId = plantilla.Id;
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task Si_se_pierde_la_respuesta_del_COMMIT_el_archivo_de_la_version_guardada_no_se_borra()
    {
        var perdida = new PerdidaDeRespuestaDelCommit();
        await using var contexto = CrearContexto(perdida);

        await AgregarAsync(contexto);

        perdida.Provocada.Should().BeTrue();
        await using var final = CrearContexto();
        var guardada = await final.PlantillasDocumentoVersion.SingleAsync(v => v.NumeroVersion == 2);
        _almacen.Archivos.Should().Equal(guardada.ArchivoOriginalUrl);
    }

    [Fact]
    public async Task Si_otra_version_gana_el_numero_se_borra_el_archivo_de_la_que_no_se_guardo()
    {
        _almacen.AlGuardar = async () =>
        {
            await using var otra = CrearContexto();
            otra.PlantillasDocumentoVersion.Add(new PlantillaDocumentoVersion(_plantillaId, 2, "ganadora.pdf", new string('b', 64)));
            await otra.SaveChangesAsync();
        };
        // La versión 2 se calcula antes de subir el archivo.
        await using var contexto = CrearContexto();

        var resultado = await AgregarAsync(contexto);

        resultado.Error.Codigo.Should().Be("Plantilla.VersionEnConflicto");
        _almacen.Archivos.Should().BeEmpty();
        _tenantActual.TenantId = null;
        (await new PlantillaDocumentoVersionRepository(contexto).PodriaExistirAsync(Guid.NewGuid()))
            .Should().BeTrue("sin Tenant propietario resuelto no se puede comprobar");
    }

    private Task<Domain.Common.Result<AgregarVersionPlantillaResultadoDto>> AgregarAsync(CaeManagerDbContext contexto) =>
        new AgregarVersionPlantillaCommandHandler(
                new PlantillaDocumentoRepository(contexto), new PlantillaDocumentoVersionRepository(contexto),
                new GuardadoConApunte(_almacen, _tenantActual, new RegistroArchivosPendientes(contexto)), new Medidor(),
                new AlcanceDatosServiceFalso(), contexto, NullLogger<AgregarVersionPlantillaCommandHandler>.Instance)
            .Handle(new AgregarVersionPlantillaCommand(_plantillaId, "%PDF-nueva"u8.ToArray(), "nueva.pdf"), CancellationToken.None);

    private CaeManagerDbContext CrearContexto(PerdidaDeRespuestaDelCommit? perdida = null)
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql =>
            {
                npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL");
                if (perdida is not null) npgsql.EnableRetryOnFailure();
            })
            .AddInterceptors(
                new AuditoriaInterceptor(new Actor()), new TenantSelladoInterceptor(_tenantActual), new ConcurrenciaOptimistaInterceptor());
        if (perdida is not null) opciones.AddInterceptors(perdida);
        return new CaeManagerDbContext(opciones.Options, new EphemeralDataProtectionProvider(), _tenantActual);
    }

    private sealed class Actor : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(ActorAuditoria.Normal(Guid.NewGuid()));

        public ActorAuditoria? ObtenerSiYaEstaResuelto() => ActorAuditoria.Normal(Guid.NewGuid());
    }

    private sealed class Medidor : IMedidorPaginasPdf
    {
        public Task<Domain.Common.Result<IReadOnlyList<TamanoPaginaPdf>>> MedirAsync(byte[] contenidoPdf, CancellationToken cancellationToken = default) =>
            Task.FromResult(Domain.Common.Result.Exito<IReadOnlyList<TamanoPaginaPdf>>([new TamanoPaginaPdf(595, 842)]));
    }

    private sealed class Almacen(Guid tenantId) : IFileStorageService
    {
        public List<string> Archivos { get; } = [];
        public Func<Task>? AlGuardar { get; set; }

        public async Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default)
        {
            if (AlGuardar is not null) await AlGuardar();
            var clave = $"{tenantId:N}/{Guid.NewGuid():N}.pdf";
            Archivos.Add(clave);
            return clave;
        }

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default)
        {
            Archivos.Remove(identificador);
            return Task.CompletedTask;
        }
    }
}
