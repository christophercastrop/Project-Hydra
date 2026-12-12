using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.InformacionCentro;
using CaeManager.Infrastructure.FileStorage;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.InformacionCentro;

public class PublicacionCentroTceBajoRuntimeTests(DosTenantsTceFixture datos) : IClassFixture<DosTenantsTceFixture>, IDisposable
{
    private readonly string _ruta = Path.Combine(Path.GetTempPath(), $"caemanager-publicacion-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_ruta)) Directory.Delete(_ruta, recursive: true);
    }

    [Fact]
    public async Task Dos_versiones_simultaneas_solo_dejan_una_nueva_version_y_su_archivo()
    {
        var centro = await datos.CrearCentroAsync(datos.X, "B10380186", "Planta norte");
        var usuario = datos.Administrador(datos.X);
        var autorizacion = new AutorizacionInbound(usuario);
        var cartera = new AlcanceDatosServiceFalso();
        var presupuesto = new PresupuestoMemoriaDocumentos(Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);
        var almacen = new DiskFileStorageService(Options.Create(new DiskFileStorageServiceOptions { Ruta = _ruta }), null!,
            new TenantActualAmbiental { TenantId = datos.X.Id }, new EphemeralDataProtectionProvider(),
            new AlertaOperativaInerte(), NullLogger<DiskFileStorageService>.Instance, presupuesto);

        // Quien envia el Command retiene el PDF con su propia reserva del presupuesto, como la capa de entrada.
        ReservaMemoriaDocumentos Reservar(byte[] contenido)
        {
            presupuesto.TryReservar(contenido.Length, out var reserva).Should().BeTrue();
            return reserva;
        }

        Guid documentoId;
        await using (var contexto = datos.Runtime(datos.X))
        {
            var alta = new PublicarInformacionCentroCommandHandler(autorizacion, usuario, contexto, cartera, almacen,
                new DocumentoInformacionCentroRepository(contexto), contexto, TimeProvider.System,
                NullLogger<PublicarInformacionCentroCommandHandler>.Instance);
            using var reservaAlta = Reservar(Pdf("Inicial"));
            var resultado = await alta.Handle(new(centro, "Normas", TipoInformacionCentro.InformacionRiesgos,
                ModalidadAcuseInformacion.Leido, Pdf("Inicial"), "inicial.pdf", reservaAlta), default);
            resultado.EsExitoso.Should().BeTrue();
            documentoId = resultado.Valor;
        }

        await using var lectura = datos.Runtime(datos.X);
        var original = await lectura.DocumentosInformacionCentro.Include(d => d.Versiones).SingleAsync();
        var inicial = original.VersionVigente;
        var barrera = new BarreraDeGuardado();
        async Task<Result<Guid>> PublicarAsync(string cambio, BarreraDeGuardado? espera)
        {
            await using var contexto = datos.Runtime(datos.X);
            using var reserva = Reservar(Pdf(cambio));
            var comando = new PublicarVersionInformacionCentroCommand(documentoId, Pdf(cambio), $"{cambio}.pdf",
                cambio, original.Version, reserva);
            IUnitOfWork guardado = espera is null ? contexto : new Guardado(contexto, espera);
            var handler = new PublicarVersionInformacionCentroCommandHandler(autorizacion, usuario, contexto, cartera,
                almacen, new DocumentoInformacionCentroRepository(contexto), guardado,
                TimeProvider.System, NullLogger<PublicarVersionInformacionCentroCommandHandler>.Instance);
            return await new ConcurrenciaBehavior<PublicarVersionInformacionCentroCommand, Result<Guid>>()
                .Handle(comando, ct => handler.Handle(comando, ct), default);
        }

        var resultados = await Task.WhenAll(PublicarAsync("Norte", barrera), PublicarAsync("Sur", barrera));
        var ganadora = resultados.Should().ContainSingle(r => r.EsExitoso).Which;
        resultados.Should().ContainSingle(r => r.EsFallido).Which.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        var cambio = resultados[0].EsExitoso ? "Norte" : "Sur";

        // Al releer tras la carrera, el token inicial ya está obsoleto antes de guardar el PDF.
        var reintento = await PublicarAsync("Reintento", null);
        reintento.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);

        await using var comprobacion = datos.Runtime(datos.X);
        var documento = await comprobacion.DocumentosInformacionCentro.Include(d => d.Versiones).SingleAsync();
        documento.Version.Should().NotBe(original.Version);
        documento.Versiones.Should().HaveCount(2);
        var anterior = documento.Versiones.Single(v => v.Id == inicial.Id);
        anterior.Estado.Should().Be(EstadoVersionInformacionCentro.Sustituida);
        anterior.ArchivoUrl.Should().Be(inicial.ArchivoUrl);
        var vigente = documento.VersionVigente;
        vigente.Id.Should().Be(ganadora.Valor);
        vigente.Numero.Should().Be(2);
        vigente.Cambio.Should().Be(cambio);
        vigente.HuellaSha256.Should().Be(ArchivosInformacionCentro.Huella(Pdf(cambio)));

        Directory.EnumerateFiles(_ruta, "*", SearchOption.AllDirectories)
            .Select(ruta => Path.GetRelativePath(_ruta, ruta).Replace('\\', '/'))
            .Should().BeEquivalentTo([inicial.ArchivoUrl, vigente.ArchivoUrl]);
        await using var archivo = await almacen.AbrirAsync(vigente.ArchivoUrl);
        using var copia = new MemoryStream();
        await archivo.CopyToAsync(copia);
        copia.ToArray().Should().Equal(Pdf(cambio));
    }

    private static byte[] Pdf(string cambio) => System.Text.Encoding.ASCII.GetBytes(
        $"%PDF-1.4\n% {cambio}\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%EOF\n");

    // Ambos handlers ya han leído el mismo token y escrito su PDF cuando se permite el primer guardado.
    private sealed class BarreraDeGuardado
    {
        private readonly TaskCompletionSource _listos = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _pendientes = 2;

        public Task EsperarAsync()
        {
            if (Interlocked.Decrement(ref _pendientes) == 0) _listos.TrySetResult();
            return _listos.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    private sealed class Guardado(IUnitOfWork contexto, BarreraDeGuardado barrera) : IUnitOfWork
    {
        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            await barrera.EsperarAsync();
            return await contexto.SaveChangesAsync(cancellationToken);
        }
    }
}
