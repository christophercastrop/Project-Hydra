using CaeManager.Application.Common;
using CaeManager.Infrastructure.FileStorage;
using CaeManager.Infrastructure.MultiTenancy;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Tests;

/// <summary>
/// <see cref="DiskFileStorageService.GuardarContenidoReservadoAsync"/> con el presupuesto saturado (revisión Codex de la #439):
/// varios formularios retienen su PDF con su reserva y uno de ellos lo publica conservando la suya. Por
/// <see cref="DiskFileStorageService.GuardarAsync"/> el almacén copia el PDF y pide tres veces su tamaño, con espera; por la vía
/// del contenido reservado lo cifra sin copiarlo, pide dos veces y no espera. En los dos casos el PDF de quien publica y su
/// reserva quedan como estaban: el invariante de la #442 (nunca hay bytes retenidos sin reserva) no depende del almacén.
/// </summary>
public sealed class DiskFileStorageServiceContenidoReservadoTests : IDisposable
{
    private const long Pdf = LimitesArchivoSubido.TamanoMaximoBytes;

    private readonly string _ruta = Path.Combine(Path.GetTempPath(), $"caemanager-reservado-{Guid.NewGuid():N}");
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly IDataProtectionProvider _proteccion = new EphemeralDataProtectionProvider();
    private readonly List<ReservaMemoriaDocumentos> _formularios = [];

    public void Dispose()
    {
        foreach (var reserva in _formularios)
            reserva.Dispose();
        if (Directory.Exists(_ruta)) Directory.Delete(_ruta, recursive: true);
    }

    /// <summary>El suelo que admite la configuración (80 MiB): es donde Codex encontró el agotamiento.</summary>
    private static PresupuestoMemoriaDocumentos PresupuestoAlMinimo(TimeSpan espera) =>
        new(Options.Create(new OpcionesPresupuestoMemoriaDocumentos
        {
            MaximoBytes = OpcionesPresupuestoMemoriaDocumentos.MinimoBytes,
            EsperaMaxima = espera
        }), TimeProvider.System);

    private DiskFileStorageService Servicio(IPresupuestoMemoriaDocumentos presupuesto) =>
        new(Options.Create(new DiskFileStorageServiceOptions { Ruta = _ruta }), null!,
            new TenantActualAmbiental { TenantId = _tenant }, _proteccion, new AlertaInerte(),
            NullLogger<DiskFileStorageService>.Instance, presupuesto);

    private string[] FicherosEnDisco() =>
        Directory.Exists(_ruta) ? Directory.GetFiles(_ruta, "*", SearchOption.AllDirectories) : [];

    /// <summary>Formularios abiertos, cada uno con un PDF del tamaño máximo retenido con su reserva.</summary>
    private async Task RetenerFormulariosAsync(IPresupuestoMemoriaDocumentos presupuesto, int cuantos)
    {
        for (var i = 0; i < cuantos; i++)
            _formularios.Add(await presupuesto.ReservarAsync(Pdf));
    }

    private static byte[] PdfDelMaximo()
    {
        var contenido = new byte[Pdf];
        Random.Shared.NextBytes(contenido);
        return contenido;
    }

    [Fact]
    public async Task Con_cinco_formularios_retenidos_la_publicacion_cabe_por_la_via_reservada_y_por_flujo_no()
    {
        var presupuesto = PresupuestoAlMinimo(TimeSpan.FromMilliseconds(200));
        await RetenerFormulariosAsync(presupuesto, 5);
        var reservaDeQuienPublica = _formularios[0];
        var pdf = PdfDelMaximo();
        var original = pdf.ToArray();

        // Control, el camino de hoy: 50 MiB retenidos más 30 MiB y 4 KiB pasan de 80 MiB; espera y se rechaza.
        await FluentActions.Awaiting(() => Servicio(presupuesto).GuardarAsync(new MemoryStream(pdf, writable: false), "informacion.pdf"))
            .Should().ThrowExactlyAsync<PresupuestoMemoriaAgotadoException>();
        FicherosEnDisco().Should().BeEmpty();

        var clave = await Servicio(presupuesto).GuardarContenidoReservadoAsync(pdf, "informacion.pdf");

        // Se descifra a mano y no con AbrirAsync, que reservaría su propio pico y no cabe junto a los cinco formularios.
        clave.Should().StartWith($"{_tenant:N}/");
        var enDisco = await File.ReadAllBytesAsync(FicherosEnDisco().Should().ContainSingle().Subject);
        var marca = "CAEBLOBv2:"u8.ToArray();
        enDisco.AsSpan(0, marca.Length).ToArray().Should().Equal(marca);
        _proteccion.CreateProtector("CaeManager.Archivos.v2", _tenant.ToString("N")).Unprotect(enDisco[marca.Length..])
            .Should().Equal(original, "se guarda el PDF entero, cifrado con la clave del Tenant");

        pdf.Should().Equal(original, "el almacén no pone a cero el PDF de quien publica: lo recupera si se rechaza");
        reservaDeQuienPublica.Bytes.Should().Be(Pdf, "la reserva de quien publica sigue cubriendo su PDF");
        presupuesto.Reservado.Should().Be(5 * Pdf, "el almacén devolvió la suya; quedan las de los formularios");
        presupuesto.EnEspera.Should().Be(0);
    }

    [Fact]
    public async Task Sin_hueco_para_el_cifrado_falla_en_el_acto_sin_esperar_ni_escribir_ni_tocar_la_reserva_de_quien_llama()
    {
        // Una espera larga: si el almacén esperase hueco en vez de fallar, la tarea no habría terminado al volver.
        var presupuesto = PresupuestoAlMinimo(TimeSpan.FromMinutes(5));
        await RetenerFormulariosAsync(presupuesto, 7);
        var pdf = PdfDelMaximo();
        var original = pdf.ToArray();

        var guardado = Servicio(presupuesto).GuardarContenidoReservadoAsync(pdf, "informacion.pdf");

        guardado.IsCompleted.Should().BeTrue("quien llama ya retiene su reserva: esperar con ella retenida bloquearía a otros");
        await FluentActions.Awaiting(() => guardado).Should().ThrowExactlyAsync<PresupuestoMemoriaAgotadoException>();
        presupuesto.EnEspera.Should().Be(0, "no se quedó en la cola");
        presupuesto.Reservado.Should().Be(7 * Pdf, "solo las reservas de los formularios");
        _formularios.Should().OnlyContain(reserva => reserva.Bytes == Pdf);
        FicherosEnDisco().Should().BeEmpty();
        pdf.Should().Equal(original);

        // Control: con dos formularios menos caben el cifrado y su copia intermedia (20 MiB y 4 KiB) y se guarda.
        _formularios[^1].Dispose();
        _formularios[^2].Dispose();
        await Servicio(presupuesto).GuardarContenidoReservadoAsync(pdf, "informacion.pdf");
        FicherosEnDisco().Should().ContainSingle();
        presupuesto.Reservado.Should().Be(5 * Pdf);
    }

    [Fact]
    public async Task Si_falla_la_escritura_devuelve_la_reserva_del_cifrado_y_no_toca_la_de_quien_llama()
    {
        var presupuesto = PresupuestoAlMinimo(TimeSpan.FromMilliseconds(200));
        await RetenerFormulariosAsync(presupuesto, 1);
        var servicio = Servicio(presupuesto);
        // Un fichero donde iría la carpeta del Tenant: crearla falla después de reservar y cifrar.
        await File.WriteAllBytesAsync(Path.Combine(_ruta, _tenant.ToString("N")), [0]);
        var pdf = "%PDF-1.4 contenido"u8.ToArray();

        await FluentActions.Awaiting(() => servicio.GuardarContenidoReservadoAsync(pdf, "informacion.pdf"))
            .Should().ThrowAsync<IOException>();

        presupuesto.Reservado.Should().Be(Pdf, "solo la del formulario: la del cifrado se devolvió");
        _formularios[0].Bytes.Should().Be(Pdf);
        pdf.Should().Equal("%PDF-1.4 contenido"u8.ToArray());
    }

    [Fact]
    public async Task Reserva_exactamente_el_cifrado_y_su_copia_intermedia_sin_esperar()
    {
        var presupuesto = new PresupuestoAnotado(PresupuestoAlMinimo(TimeSpan.FromMilliseconds(200)));
        var pdf = new byte[300 * 1024];
        Random.Shared.NextBytes(pdf);

        await Servicio(presupuesto).GuardarContenidoReservadoAsync(pdf, "informacion.pdf");

        presupuesto.SinEspera.Should().Equal([2L * pdf.Length + 4 * 1024], "dos veces el contenido y 4 KiB, en una sola reserva");
        presupuesto.ConEspera.Should().Be(0);
        presupuesto.Interno.Reservado.Should().Be(0);
    }

    /// <summary>
    /// Lo que el guardado asigna antes de su primera espera de disco: el cifrado y nada más del tamaño del documento. Una copia
    /// interna del contenido (un megabyte más) o un búfer de escritura (80 KiB con el tamaño habitual de <c>FileStream</c>)
    /// pasarían de la holgura; los objetos pequeños de la escritura caben en ella.
    /// </summary>
    [Fact]
    public async Task Asigna_solo_lo_que_asigna_el_cifrado_sin_copiar_el_contenido_ni_bufer_de_escritura()
    {
        const long Holgura = 32 * 1024;
        var servicio = Servicio(PresupuestoAlMinimo(TimeSpan.FromMilliseconds(200)));
        var pdf = new byte[1024 * 1024];
        Random.Shared.NextBytes(pdf);
        var protector = _proteccion.CreateProtector("CaeManager.Archivos.v2", _tenant.ToString("N"));
        // Calentamiento: el llavero efímero, el JIT y la carpeta del Tenant no cuentan.
        await servicio.GuardarContenidoReservadoAsync(pdf, "calentamiento.pdf");
        protector.Protect(pdf);

        var antesDelCifrado = GC.GetAllocatedBytesForCurrentThread();
        protector.Protect(pdf);
        var cifrado = GC.GetAllocatedBytesForCurrentThread() - antesDelCifrado;

        var antes = GC.GetAllocatedBytesForCurrentThread();
        var guardado = servicio.GuardarContenidoReservadoAsync(pdf, "informacion.pdf");
        var asignado = GC.GetAllocatedBytesForCurrentThread() - antes;
        await guardado;

        asignado.Should().BeLessThan(cifrado + Holgura,
            $"el cifrado asigna {cifrado} bytes; el guardado no copia el contenido ni usa búfer de escritura");
    }

    [Fact]
    public async Task Una_cancelacion_despues_de_reservar_devuelve_la_reserva_y_no_deja_fichero()
    {
        using var cancelacion = new CancellationTokenSource();
        var presupuesto = new PresupuestoAnotado(PresupuestoAlMinimo(TimeSpan.FromMilliseconds(200)))
        {
            TrasReservar = cancelacion.Cancel
        };
        var pdf = "%PDF-1.4 contenido"u8.ToArray();

        await FluentActions.Awaiting(() => Servicio(presupuesto).GuardarContenidoReservadoAsync(pdf, "informacion.pdf", cancelacion.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        presupuesto.SinEspera.Should().ContainSingle("la reserva se llegó a tomar antes de cancelar");
        presupuesto.Interno.Reservado.Should().Be(0, "y se devolvió");
        FicherosEnDisco().Should().BeEmpty("ni el definitivo ni el temporal");
    }

    /// <summary>Anota lo que se pide sin esperar y cuántas reservas esperan; puede actuar justo después de reservar.</summary>
    private sealed class PresupuestoAnotado(PresupuestoMemoriaDocumentos interno) : IPresupuestoMemoriaDocumentos
    {
        public PresupuestoMemoriaDocumentos Interno { get; } = interno;
        public List<long> SinEspera { get; } = [];
        public int ConEspera { get; private set; }
        public Action? TrasReservar { get; init; }

        public long Maximo => Interno.Maximo;

        public ValueTask<ReservaMemoriaDocumentos> ReservarAsync(long bytes, CancellationToken cancellationToken = default)
        {
            ConEspera++;
            return Interno.ReservarAsync(bytes, cancellationToken);
        }

        public bool TryReservar(long bytes, out ReservaMemoriaDocumentos reserva)
        {
            SinEspera.Add(bytes);
            var concedida = Interno.TryReservar(bytes, out reserva);
            if (concedida)
                TrasReservar?.Invoke();
            return concedida;
        }
    }

    [Fact]
    public async Task Sin_tenant_resuelto_no_reserva_ni_escribe()
    {
        var presupuesto = PresupuestoAlMinimo(TimeSpan.FromMilliseconds(200));
        var sinTenant = new DiskFileStorageService(Options.Create(new DiskFileStorageServiceOptions { Ruta = _ruta }), null!,
            new TenantActualAmbiental(), _proteccion, new AlertaInerte(), NullLogger<DiskFileStorageService>.Instance, presupuesto);

        await FluentActions.Awaiting(() => sinTenant.GuardarContenidoReservadoAsync("%PDF-1.4"u8.ToArray(), "informacion.pdf"))
            .Should().ThrowExactlyAsync<InvalidOperationException>();
        presupuesto.Reservado.Should().Be(0);
        FicherosEnDisco().Should().BeEmpty();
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
