using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Infrastructure.FileStorage;
using CaeManager.Infrastructure.MultiTenancy;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Tests;

public sealed class VolumenDocumentalTests : IDisposable
{
    private readonly string _raiz = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _volumen = Guid.NewGuid();
    private string Ruta => Path.Combine(_raiz, "montaje");
    private string Marca => Path.Combine(Ruta, ".talveg-volumen");

    private DiskFileStorageService Crear(Guid? id, IAnalizadorAntivirusLocal? motor = null, bool exigir = false) =>
        new(Options.Create(new DiskFileStorageServiceOptions
        {
            Ruta = Ruta,
            ExigirAntivirus = exigir,
            ExigirIdentidadVolumen = true,
            IdVolumen = id
        }), null!, new TenantActualAmbiental { TenantId = _tenant }, new EphemeralDataProtectionProvider(),
            new Alerta(), NullLogger<DiskFileStorageService>.Instance,
            new PresupuestoMemoriaDocumentos(Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System), motor);

    [Fact]
    public async Task El_desmontaje_y_la_carpeta_recreada_no_acreditan_ausencia_ni_permiten_escribir_o_borrar()
    {
        var disco = Crear(_volumen);
        Directory.Exists(Ruta).Should().BeFalse();
        Directory.CreateDirectory(Ruta);
        File.WriteAllText(Marca, _volumen.ToString("N"));
        var (clave, deshacer) = await disco.GuardarReversibleAsync([5], "a.pdf");
        (await disco.ConsultarDisponibilidadAsync(clave)).Should().Be(DisponibilidadArchivo.Disponible);

        var apartado = Path.Combine(_raiz, "desmontado");
        Directory.Move(Ruta, apartado);
        await ComprobarCierre();
        Directory.Exists(Ruta).Should().BeFalse();
        Directory.CreateDirectory(Path.Combine(Ruta, _tenant.ToString("N")));
        await ComprobarCierre();
        var señuelo = Path.Combine(Ruta, clave);
        File.WriteAllBytes(señuelo, [9]);
        File.WriteAllText(Marca, Guid.NewGuid().ToString("N"));
        await ComprobarCierre();
        File.ReadAllBytes(señuelo).Should().Equal((byte)9);
        Directory.Move(Ruta, Path.Combine(_raiz, "otra"));
        Directory.Move(apartado, Ruta);

        await disco.VerificarVolumenAsync(default);
        await using (var lectura = await disco.AbrirAsync(clave))
            lectura.ReadByte().Should().Be(5);
        await disco.EliminarAsync(clave);
        (await disco.ConsultarDisponibilidadAsync(clave)).Should().Be(DisponibilidadArchivo.Ausente);
        await disco.GuardarContenidoReservadoAsync([6], "b.pdf");

        async Task ComprobarCierre()
        {
            (await disco.ConsultarDisponibilidadAsync(clave)).Should().Be(DisponibilidadArchivo.SinComprobar);
            await Assert.ThrowsAsync<IOException>(() => disco.VerificarVolumenAsync(default));
            await Assert.ThrowsAsync<IOException>(() => disco.GuardarAsync(new MemoryStream([1]), "a.pdf"));
            await Assert.ThrowsAsync<IOException>(() => disco.EliminarAsync(clave));
            await Assert.ThrowsAsync<IOException>(deshacer);
            await Assert.ThrowsAsync<IOException>(() => disco.AbrirAsync(clave));
        }
    }

    [Fact]
    public async Task Sin_identidad_configurada_o_con_desmontaje_en_el_apunte_no_se_publica()
    {
        Directory.CreateDirectory(Ruta);
        File.WriteAllText(Marca, _volumen.ToString("N"));
        await Assert.ThrowsAsync<IOException>(() => Crear(null).VerificarVolumenAsync(default));
        await Assert.ThrowsAsync<IOException>(() => Crear(_volumen).GuardarApuntandoAsync(
            new MemoryStream([1]), "a.pdf", (_, _) =>
            {
                File.Delete(Marca);
                return Task.CompletedTask;
            }));
        Directory.GetFiles(Ruta, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Theory]
    [InlineData(ResultadoAntivirus.Deteccion)]
    [InlineData(ResultadoAntivirus.Indisponible)]
    public async Task Antivirus_solo_publica_y_abre_el_contenido_limpio(ResultadoAntivirus rechazo)
    {
        Directory.CreateDirectory(Ruta);
        File.WriteAllText(Marca, _volumen.ToString("N"));
        var motor = new Motor();
        var disco = Crear(_volumen, motor);
        var muestra = "%PDF-1.7"u8.ToArray();
        var clave = await disco.GuardarContenidoReservadoAsync(muestra, "prueba.pdf");
        await using (var lectura = await disco.AbrirAsync(clave))
            lectura.ReadByte().Should().Be(muestra[0]);
        motor.Recibidos.Should().HaveCount(2);
        foreach (var bytes in motor.Recibidos) bytes.Should().Equal(muestra);

        motor.Resultado = rechazo;
        var apuntado = false;
        var error = await Assert.ThrowsAsync<AnalisisAntivirusException>(() =>
            disco.GuardarApuntandoAsync(new MemoryStream(muestra), "adjunto.pdf", (_, _) =>
            {
                apuntado = true;
                return Task.CompletedTask;
            }));
        error.Resultado.Should().Be(rechazo);
        apuntado.Should().BeFalse();
        await Assert.ThrowsAsync<AnalisisAntivirusException>(() => disco.GuardarReversibleAsync(muestra, "copia.pdf"));
        await Assert.ThrowsAsync<AnalisisAntivirusException>(() => disco.AbrirAsync(clave));
        await Assert.ThrowsAsync<AnalisisAntivirusException>(() => disco.AbrirHastaAsync(clave, 100));
        Directory.GetFiles(Path.Combine(Ruta, _tenant.ToString("N"))).Should().ContainSingle();
        motor.Resultado = ResultadoAntivirus.Limpio;
        (await new VerificadorArchivoAlmacenado(disco).EsDocumentoValidoAsync(clave)).Should().BeTrue();
    }

    [Fact]
    public async Task Antivirus_ausente_lectura_incompleta_y_fallo_del_motor_impiden_guardar()
    {
        Directory.CreateDirectory(Ruta);
        File.WriteAllText(Marca, _volumen.ToString("N"));
        foreach (var motor in new Motor?[] { null, new() { Incompleto = true }, new() { Fallo = true } })
        {
            var disco = Crear(_volumen, motor, exigir: true);
            var error = await Assert.ThrowsAsync<AnalisisAntivirusException>(() =>
                disco.GuardarAsync(new MemoryStream([1]), "prueba.pdf"));
            error.Resultado.Should().Be(ResultadoAntivirus.Indisponible);
        }
        Directory.GetDirectories(Ruta).Should().BeEmpty();
    }

    private sealed class Motor : IAnalizadorAntivirusLocal
    {
        public List<byte[]> Recibidos { get; } = [];
        public ResultadoAntivirus Resultado { get; set; } = ResultadoAntivirus.Limpio;
        public bool Fallo { get; init; }
        public bool Incompleto { get; init; }

        public async Task<ResultadoAntivirus> AnalizarAsync(Stream contenido, CancellationToken cancellationToken)
        {
            if (Fallo) throw new TimeoutException();
            if (Incompleto) return ResultadoAntivirus.Limpio;
            using var copia = new MemoryStream();
            await contenido.CopyToAsync(copia, cancellationToken);
            Recibidos.Add(copia.ToArray());
            return Resultado;
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_raiz)) Directory.Delete(_raiz, recursive: true);
    }

    private sealed class Alerta : IAlertaOperativa
    {
        public void Emitir(string mensaje, NivelAlertaOperativa nivel) { }
        public void CapturarExcepcion(Exception excepcion) { }
        public void DejarMigaDePan(string mensaje) { }
        public IDisposable IniciarAmbitoDeCaptura() => throw new NotSupportedException();
    }
}
