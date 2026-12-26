using CaeManager.Application.Common;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Infrastructure.FileStorage;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Web.Documentos;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Tests;

/// <summary>
/// Con el presupuesto saturado, Información del Centro hace crecer la reserva del PDF hasta el cifrado al publicar
/// (<see cref="FlujoConReservaDeGuardado.Prestar"/>) y la presta al almacén con él. Si solo se reservó el claro, el guardado con
/// <see cref="DiskFileStorageService.GuardarContenidoReservadoAsync"/> necesita cubrir además el cifrado.
/// En ambos casos quien llama conserva el PDF y la reserva.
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

    [Fact]
    public async Task Compensar_tras_cambiar_de_tenant_solo_retira_la_copia_recien_creada()
    {
        var tenant = new TenantActualAmbiental { TenantId = _tenant };
        IFileStorageService servicio = new DiskFileStorageService(
            Options.Create(new DiskFileStorageServiceOptions { Ruta = _ruta }), null!, tenant,
            _proteccion, new AlertaInerte(), NullLogger<DiskFileStorageService>.Instance,
            PresupuestoAlMinimo(TimeSpan.FromSeconds(1)));
        var anterior = await servicio.GuardarContenidoReservadoAsync([1], "anterior.pdf");
        var (_, deshacer) = await servicio.GuardarReversibleAsync([2], "copia.pdf");
        tenant.TenantId = Guid.NewGuid();
        var otro = await servicio.GuardarContenidoReservadoAsync([3], "otro.pdf");
        await deshacer();
        FicherosEnDisco().Select(Path.GetFileName).Should().BeEquivalentTo(Path.GetFileName(anterior), Path.GetFileName(otro));
    }

    [Fact]
    public async Task La_clave_se_entrega_antes_de_que_exista_ningun_fichero()
    {
        var servicio = Servicio(PresupuestoAlMinimo(TimeSpan.FromSeconds(1)));
        string? apuntada = null;
        string[]? enDiscoAlApuntar = null;

        var clave = await servicio.GuardarApuntandoAsync(new MemoryStream([1, 2, 3]), "a.pdf", (recibida, _) =>
        {
            (apuntada, enDiscoAlApuntar) = (recibida, FicherosEnDisco());
            return Task.CompletedTask;
        });

        apuntada.Should().Be(clave);
        enDiscoAlApuntar.Should().BeEmpty("ni siquiera el temporal puede existir antes de que la clave esté apuntada");
        (await servicio.ExisteAsync(clave)).Should().BeTrue();
    }

    [Fact]
    public async Task Si_no_se_puede_apuntar_no_se_escribe_nada_y_la_memoria_se_devuelve()
    {
        var presupuesto = PresupuestoAlMinimo(TimeSpan.FromSeconds(1));
        var guardar = () => Servicio(presupuesto).GuardarApuntandoAsync(
            new MemoryStream([1, 2, 3]), "a.pdf", (_, _) => throw new TimeoutException("base caída"));

        await guardar.Should().ThrowAsync<TimeoutException>();

        FicherosEnDisco().Should().BeEmpty();
        presupuesto.TryReservar(OpcionesPresupuestoMemoriaDocumentos.MinimoBytes, out var todo).Should().BeTrue();
        todo!.Dispose();
    }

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
    public async Task La_lectura_y_el_guardado_comparten_una_reserva_que_crece_al_publicar()
    {
        var presupuesto = new PresupuestoAnotado(PresupuestoAlMinimo(TimeSpan.FromMilliseconds(200)));
        var servicio = Servicio(presupuesto);
        var pdf = PdfDelMaximo();
        "%PDF-1.4"u8.CopyTo(pdf);
        var archivo = new ArchivoNavegadorFalso("normas.pdf", pdf);
        var pico = 3L * pdf.Length + 4096;
        using (var lectura = await ArchivoSubidoReservado.LeerAsync(archivo, presupuesto))
        {
            lectura.Reserva.Bytes.Should().Be(pdf.Length, "mientras el PDF espera en el formulario solo se retiene el PDF");
            // Otros formularios ocupan todo menos lo justo para que esta reserva crezca hasta el cifrado.
            using var resto = await presupuesto.Interno.ReservarAsync(presupuesto.Maximo - pico);
            var publicado = await ArchivosInformacionCentro.GuardarSiEsValidoAsync(
                lectura.Contenido, archivo.Name, _tenant, servicio, lectura.Reserva, CancellationToken.None);

            publicado.Should().NotBeNull();
            publicado!.HuellaSha256.Should().Be(ArchivosInformacionCentro.Huella(pdf));
            FicherosEnDisco().Should().ContainSingle();
            presupuesto.ConEspera.Should().Be(1, "solo se pide la reserva de la lectura");
            presupuesto.SinEspera.Should().BeEmpty("el cifrado lo cubre la misma reserva, que crece; no se pide otra");
            // Creció justo hasta el pico (con un byte menos falla: ver Sin_hueco_para_crecer_…) y, terminada la escritura
            // cifrada, el suplemento se devuelve: no se retiene mientras el Command confirma (Codex, #534 ronda 1).
            lectura.Reserva.Bytes.Should().Be(pdf.Length, "tras GuardarAsync la reserva vuelve a cubrir solo el PDF");
            presupuesto.Interno.Reservado.Should().Be(presupuesto.Maximo - pico + pdf.Length,
                "el almacén no devuelve la reserva prestada: el PDF sigue siendo de quien lo subió");
            lectura.Contenido.AsSpan().SequenceEqual(pdf).Should().BeTrue();
        }
        presupuesto.Interno.Reservado.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Al_cancelar_o_fallar_la_escritura_solo_quien_subio_el_PDF_devuelve_la_reserva(bool cancelar)
    {
        var presupuesto = new PresupuestoAnotado(PresupuestoAlMinimo(TimeSpan.FromMilliseconds(200)));
        var servicio = Servicio(presupuesto);
        var pdf = "%PDF-1.4 contenido"u8.ToArray();
        var archivo = new ArchivoNavegadorFalso("normas.pdf", pdf);
        if (!cancelar)
            await File.WriteAllBytesAsync(Path.Combine(_ruta, _tenant.ToString("N")), [0]);

        using (var lectura = await ArchivoSubidoReservado.LeerAsync(archivo, presupuesto))
        {
            var guardar = FluentActions.Awaiting(() => ArchivosInformacionCentro.GuardarSiEsValidoAsync(
                lectura.Contenido, archivo.Name, _tenant, servicio, lectura.Reserva, new CancellationToken(cancelar)));
            if (cancelar)
                await guardar.Should().ThrowAsync<OperationCanceledException>();
            else
                await guardar.Should().ThrowAsync<IOException>();

            presupuesto.ConEspera.Should().Be(1);
            presupuesto.SinEspera.Should().BeEmpty();
            lectura.Reserva.Bytes.Should().Be(pdf.Length, "también si la escritura falla, el suplemento del cifrado se devuelve");
            lectura.Contenido.Should().Equal(pdf);
        }
        presupuesto.Interno.Reservado.Should().Be(0);
    }

    [Fact]
    public async Task Una_reserva_que_solo_cubre_el_claro_no_autoriza_el_cifrado()
    {
        var presupuesto = PresupuestoAlMinimo(TimeSpan.FromMilliseconds(200));
        var pdf = "%PDF-1.4 contenido"u8.ToArray();
        using var reserva = await presupuesto.ReservarAsync(pdf.Length);
        using var flujo = new FlujoConReservaDeGuardado(pdf, reserva);
        await FluentActions.Awaiting(() => Servicio(presupuesto).GuardarAsync(flujo, "normas.pdf"))
            .Should().ThrowAsync<InvalidOperationException>();
        FicherosEnDisco().Should().BeEmpty();
        presupuesto.Reservado.Should().Be(pdf.Length);
    }

    /// <summary>
    /// Presupuesto justo: falta un byte para que la reserva del PDF crezca hasta el cifrado. La publicación falla en el acto
    /// con <see cref="PresupuestoMemoriaAgotadoException"/> (el aviso de «vuelve a intentarlo»), no escribe nada y la reserva
    /// queda en el PDF, como estaba (decisión de la coordinadora, 2026-12-12).
    /// </summary>
    [Fact]
    public async Task Sin_hueco_para_crecer_la_publicacion_falla_y_la_reserva_sigue_cubriendo_solo_el_PDF()
    {
        var presupuesto = new PresupuestoAnotado(PresupuestoAlMinimo(TimeSpan.FromMilliseconds(200)));
        var servicio = Servicio(presupuesto);
        var pdf = PdfDelMaximo();
        "%PDF-1.4"u8.CopyTo(pdf);
        var archivo = new ArchivoNavegadorFalso("normas.pdf", pdf);
        var pico = 3L * pdf.Length + 4096;
        using (var lectura = await ArchivoSubidoReservado.LeerAsync(archivo, presupuesto))
        {
            using var resto = await presupuesto.Interno.ReservarAsync(presupuesto.Maximo - pico + 1);

            await FluentActions.Awaiting(() => ArchivosInformacionCentro.GuardarSiEsValidoAsync(
                    lectura.Contenido, archivo.Name, _tenant, servicio, lectura.Reserva, CancellationToken.None))
                .Should().ThrowAsync<PresupuestoMemoriaAgotadoException>();

            FicherosEnDisco().Should().BeEmpty();
            lectura.Reserva.Bytes.Should().Be(pdf.Length, "la reserva no crece a medias");
            presupuesto.Interno.Reservado.Should().Be(pdf.Length + presupuesto.Maximo - pico + 1);
            presupuesto.SinEspera.Should().BeEmpty();
            presupuesto.ConEspera.Should().Be(1, "crecer no espera hueco");
            lectura.Contenido.AsSpan().SequenceEqual(pdf).Should().BeTrue();
        }
        presupuesto.Interno.Reservado.Should().Be(0);
    }

    [Fact]
    public async Task Un_flujo_ya_leido_en_parte_no_autoriza_el_cifrado()
    {
        var presupuesto = PresupuestoAlMinimo(TimeSpan.FromMilliseconds(200));
        var pdf = "%PDF-1.4 contenido"u8.ToArray();
        using var reserva = await presupuesto.ReservarAsync(FlujoConReservaDeGuardado.Pico(pdf.Length));
        using var flujo = new FlujoConReservaDeGuardado(pdf, reserva) { Position = 1 };
        await FluentActions.Awaiting(() => Servicio(presupuesto).GuardarAsync(flujo, "normas.pdf"))
            .Should().ThrowAsync<InvalidOperationException>();
        FicherosEnDisco().Should().BeEmpty();
        presupuesto.Reservado.Should().Be(FlujoConReservaDeGuardado.Pico(pdf.Length));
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
