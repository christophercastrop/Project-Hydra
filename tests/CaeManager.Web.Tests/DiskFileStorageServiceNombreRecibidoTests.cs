using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.FileStorage;
using CaeManager.Infrastructure.MultiTenancy;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Tests;

/// <summary>
/// El nombre normalizado de un adjunto entrante, guardado en el almacén real sobre una carpeta temporal: el doble de las
/// pruebas de ingesta no quita los sufijos «.tmp-…» ni escribe en disco, y ahí es donde un nombre raro perdía el archivo o
/// cambiaba de extensión.
/// </summary>
public sealed class DiskFileStorageServiceNombreRecibidoTests : IDisposable
{
    private readonly string _ruta = Path.Combine(Path.GetTempPath(), $"caemanager-nombre-{Guid.NewGuid():N}");
    private readonly DiskFileStorageService _almacen;

    public DiskFileStorageServiceNombreRecibidoTests() =>
        _almacen = new DiskFileStorageService(
            Options.Create(new DiskFileStorageServiceOptions { Ruta = _ruta }), null!,
            new TenantActualAmbiental { TenantId = Guid.NewGuid() }, new EphemeralDataProtectionProvider(), new AlertaInerte(),
            NullLogger<DiskFileStorageService>.Instance,
            new PresupuestoMemoriaDocumentos(Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System));

    public void Dispose()
    {
        if (Directory.Exists(_ruta)) Directory.Delete(_ruta, recursive: true);
    }

    public static TheoryData<string, string> NombresLargosConSufijoTemporal() => new()
    {
        { new string('a', 250) + ".pdfxxxx.tmp-1", ".pdfxxxx" },
        { "a." + new string('x', 254) + ".pdf.tmp-1", ".pdf" },
    };

    [Theory]
    [MemberData(nameof(NombresLargosConSufijoTemporal))]
    public async Task El_nombre_acortado_se_guarda_con_la_misma_extension_que_el_recibido(string recibido, string extension)
    {
        var acortado = AdjuntoMensaje.NormalizarNombreArchivoRecibido(recibido);

        Path.GetExtension(await GuardarYReleerAsync(recibido)).Should().Be(extension);
        Path.GetExtension(await GuardarYReleerAsync(acortado)).Should().Be(extension);
        Path.GetExtension(acortado).Should().Be(extension, "el nombre que se enseña declara lo mismo que la clave");
    }

    /// <summary>La extensión entera en la clave pasaría de los 255 que admite el sistema de ficheros en un nombre.</summary>
    [Theory]
    [InlineData(NombreArchivoDefinitivo.LongitudMaximaExtension + 1)]
    [InlineData(191)]
    [InlineData(253)]
    public async Task Un_nombre_que_cabe_con_una_extension_larguisima_se_guarda_sin_extension(int longitudExtension)
    {
        var recibido = "a." + new string('x', longitudExtension - 1);

        var clave = await GuardarYReleerAsync(AdjuntoMensaje.NormalizarNombreArchivoRecibido(recibido));

        Path.GetExtension(clave).Should().BeEmpty();
    }

    [Fact]
    public async Task La_extension_mas_larga_admitida_se_conserva_en_la_clave()
    {
        var extension = "." + new string('x', NombreArchivoDefinitivo.LongitudMaximaExtension - 1);

        Path.GetExtension(await GuardarYReleerAsync("a" + extension)).Should().Be(extension);
    }

    private async Task<string> GuardarYReleerAsync(string nombre)
    {
        byte[] contenido = [1, 2, 3];
        using var flujo = new MemoryStream(contenido);
        var clave = await _almacen.GuardarAsync(flujo, nombre);

        await using var abierto = await _almacen.AbrirAsync(clave);
        using var leido = new MemoryStream();
        await abierto.CopyToAsync(leido);
        leido.ToArray().Should().Equal(contenido);
        return clave;
    }

    private sealed class AlertaInerte : IAlertaOperativa
    {
        public void Emitir(string mensaje, NivelAlertaOperativa nivel) { }
        public void CapturarExcepcion(Exception excepcion) { }
        public void DejarMigaDePan(string mensaje) { }
        public IDisposable IniciarAmbitoDeCaptura() => new SinAmbito();

        private sealed class SinAmbito : IDisposable
        {
            public void Dispose() { }
        }
    }
}
