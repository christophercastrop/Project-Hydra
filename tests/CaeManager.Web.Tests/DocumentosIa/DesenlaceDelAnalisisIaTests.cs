using System.Diagnostics.Metrics;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.Verificacion;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Trabajadores.Deteccion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Notificaciones;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.DocumentosIa;
using CaeManager.Web.Tests.Coordinacion;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Web.Tests.DocumentosIa;

/// <summary>
/// Lo que el procesador real hace con cada desenlace de un análisis con IA: si el servicio devuelve un motivo, el trabajo
/// queda descartado con él, sin campana y sin contar en la métrica; si devuelve <c>null</c>, completado, con una campana
/// y una unidad en la métrica. Solo los servicios de análisis y la base son dobles.
/// </summary>
public class DesenlaceDelAnalisisIaTests
{
    private const string Motivo = "El tratamiento con IA no está habilitado para el Tenant propietario.";

    /// <summary>
    /// El contador es estático y otras clases de prueba lo incrementan a la vez. La medida llega en el mismo contexto de
    /// ejecución que la emite, así que esta marca separa las propias.
    /// </summary>
    private static readonly AsyncLocal<Guid?> Marca = new();

    [Theory]
    [InlineData(TipoAnalisisDocumento.VerificacionIa)]
    [InlineData(TipoAnalisisDocumento.DeteccionTrabajadores)]
    public async Task Un_analisis_que_no_se_hizo_queda_descartado_con_su_motivo_y_no_avisa_ni_cuenta(TipoAnalisisDocumento tipo)
    {
        var (trabajo, campanas, contados, guardados) = await ProcesarAsync(tipo, Motivo);

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Descartado);
        trabajo.MotivoDescarte.Should().Be(Motivo);
        trabajo.Intentos.Should().Be(0, "no es un fallo: no se reintenta");
        campanas.Should().BeEmpty("no se ha revisado nada que anunciar");
        contados.Should().Be(0, "la métrica cuenta análisis hechos");
        guardados.Should().Be(1);
    }

    [Theory]
    [InlineData(TipoAnalisisDocumento.VerificacionIa, "Verificación automática terminada")]
    [InlineData(TipoAnalisisDocumento.DeteccionTrabajadores, "Detección de personal terminada")]
    public async Task Un_analisis_hecho_queda_completado_avisa_una_vez_y_cuenta_una_vez(TipoAnalisisDocumento tipo, string titulo)
    {
        var (trabajo, campanas, contados, guardados) = await ProcesarAsync(tipo, motivo: null);

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Completado);
        trabajo.MotivoDescarte.Should().BeNull();
        campanas.Should().ContainSingle().Which.Titulo.Should().Be(titulo);
        campanas[0].UsuarioDestinatarioId.Should().Be(trabajo.UsuarioSolicitanteId!.Value);
        contados.Should().Be(1);
        guardados.Should().Be(1);
    }

    /// <summary>
    /// El aviso lleva a las propuestas y adonde se puede volver a pedir. Si el Documento ya no está o no se puede leer, al
    /// listado de Trabajadores: el desenlace se guarda igual.
    /// </summary>
    [Theory]
    [InlineData(true, "existe", true)]
    [InlineData(false, "existe", true)]
    [InlineData(false, "no-esta", false)]
    [InlineData(false, "no-se-lee", false)]
    public async Task La_campana_de_una_deteccion_enlaza_a_la_deteccion_de_su_Empresa(bool conExito, string documentoEnLaBase, bool aSuEmpresa)
    {
        var documento = Documento.DeEmpresa(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 9, 1), VigenciaDocumento.NoCaduca, "listado.pdf");
        var (trabajo, campanas, _, guardados) = await ProcesarAsync(
            TipoAnalisisDocumento.DeteccionTrabajadores, motivo: null, conExito ? null : new FileNotFoundException(),
            documentoEnLaBase == "existe" ? documento : null, documentosIlegibles: documentoEnLaBase == "no-se-lee");

        trabajo.Estado.Should().Be(conExito ? EstadoTrabajoAnalisisDocumento.Completado : EstadoTrabajoAnalisisDocumento.Fallido);
        guardados.Should().Be(1);
        campanas.Should().ContainSingle().Which.UrlAccion.Should().Be(
            aSuEmpresa ? $"/empresas/{documento.EmpresaId}/deteccion-trabajadores" : "/trabajadores");
    }

    /// <summary>
    /// Sin turno para leer el PDF no se ha leído nada: se aplaza sin gastar un intento. Pasado un día cuenta como fallo, para
    /// no esperar sin fin en una instancia que ya no puede leer.
    /// </summary>
    [Theory]
    [InlineData(1, 0)]
    [InlineData(25, 1)]
    public async Task Sin_turno_para_leer_se_aplaza_sin_gastar_un_intento_durante_un_dia(int horas, int intentos)
    {
        var (trabajo, campanas, _, _) = await ProcesarAsync(
            TipoAnalisisDocumento.DeteccionTrabajadores, motivo: null, new PresupuestoMemoriaAgotadoException(), horasDesdeQueSePidio: horas);

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Pendiente);
        trabajo.Intentos.Should().Be(intentos);
        campanas.Should().BeEmpty();
        if (intentos == 0)
            trabajo.SiguienteIntentoEnUtc.Should().BeAfter(DateTime.UtcNow);
    }

    /// <summary>La cola no sabe si se llegaron a cotejar los datos: el aviso no puede afirmarlo.</summary>
    [Fact]
    public async Task El_aviso_de_una_comprobacion_oficial_no_afirma_lo_que_no_consta()
    {
        var (_, campanas, _, _) = await ProcesarAsync(TipoAnalisisDocumento.VerificacionFirmaDigital, motivo: null);

        campanas.Should().ContainSingle().Which.Mensaje.Should().NotContain("cotejado").And.NotContain("verificado").And.Contain("Mira el resultado");
    }

    /// <summary>
    /// Cada aplazamiento mueve la fecha desde la que el trabajo está disponible, así que la antigüedad de la cola no ve que lleva
    /// horas sin leerse: lo dice quien lo aplaza. Con el turno ocupado, además, no se reclama otro del mismo Tenant en esa vuelta.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_trabajo_que_sigue_sin_turno_acaba_alertando_y_no_se_reclama_otro_en_la_misma_vuelta(bool vistoTodoElRato)
    {
        var trabajo = new TrabajoAnalisisDocumento(Guid.NewGuid(), Guid.NewGuid(), TipoAnalisisDocumento.DeteccionTrabajadores);
        var emitidas = new List<string>();
        var reclamos = 0;
        var tenants = new TenantsQueryContextFalso();
        tenants.ListaTenants.Add(new Domain.Tenants.Tenant("Tenant propietario de prueba"));
        await using var proveedor = new ServiceCollection()
            .AddSingleton<ITenantsQueryContext>(tenants)
            .AddSingleton(SondeoConRetrocesoTests.Doble<ITrabajoAnalisisDocumentoRepository>.Crear(m =>
            {
                if (m.Name != nameof(ITrabajoAnalisisDocumentoRepository.ReclamarSiguientePendienteAsync)) return null;
                reclamos++;
                trabajo.MarcarEnProceso();
                return Task.FromResult<TrabajoAnalisisDocumento?>(trabajo);
            }))
            .AddSingleton(SondeoConRetrocesoTests.Doble<IUnitOfWork>.Crear(_ => null))
            .AddSingleton<IDeteccionTrabajadoresService>(new DeteccionFija(null, new PresupuestoMemoriaAgotadoException()))
            .BuildServiceProvider();
        var reloj = new RelojMovil();
        using var servicio = new ProcesadorAnalisisDocumentoHostedService(
            proveedor.GetRequiredService<IServiceScopeFactory>(), new LiderDeUnCiclo(),
            SondeoConRetrocesoTests.Doble<IAlertaOperativa>.CrearConArgumentos((m, argumentos) =>
            {
                if (m.Name == nameof(IAlertaOperativa.Emitir)) emitidas.Add((string)argumentos[0]!);
                return null;
            }),
            reloj, NullLogger<ProcesadorAnalisisDocumentoHostedService>.Instance);

        await servicio.SondearTodosLosTenantsAsync(CancellationToken.None);
        reclamos.Should().Be(1);
        emitidas.Should().BeEmpty("acaba de quedarse sin turno");

        if (!vistoTodoElRato)
        {
            // Otra réplica llevó la cola mientras tanto, y pudo leerlo: esa hora no cuenta como espera.
            reloj.Avanzar(TimeSpan.FromHours(1));
            await servicio.SondearTodosLosTenantsAsync(CancellationToken.None);
            emitidas.Should().BeEmpty();
            return;
        }

        for (var minutos = 0; minutos < 40; minutos += 10)
        {
            reloj.Avanzar(TimeSpan.FromMinutes(10));
            await servicio.SondearTodosLosTenantsAsync(CancellationToken.None);
        }

        emitidas.Should().ContainSingle("el aviso no se repite en cada vuelta").Which.Should().Contain(trabajo.Id.ToString());
    }

    private sealed class RelojMovil : TimeProvider
    {
        private DateTimeOffset _ahora = DateTimeOffset.UtcNow;

        public void Avanzar(TimeSpan cuanto) => _ahora += cuanto;

        public override DateTimeOffset GetUtcNow() => _ahora;
    }

    /// <summary>Pedido hace tres horas: aplazado hasta hace un momento no lleva tres horas en la cola, tampoco tras un apagado.</summary>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task La_alerta_de_cola_estancada_no_cuenta_el_tiempo_aplazado(bool aplazado, int alertas)
    {
        var trabajo = new TrabajoAnalisisDocumento(Guid.NewGuid(), Guid.NewGuid(), TipoAnalisisDocumento.VerificacionIa);
        typeof(TrabajoAnalisisDocumento).GetProperty(nameof(TrabajoAnalisisDocumento.CreadoEnUtc))!.SetValue(trabajo, DateTime.UtcNow.AddHours(-3));
        if (aplazado)
        {
            trabajo.MarcarEnProceso();
            trabajo.Aplazar(DateTime.UtcNow.AddMinutes(-1));
        }
        trabajo.MarcarEnProceso();
        trabajo.DevolverAPendienteTrasCancelacion();

        var emitidas = new List<string>();
        var tenants = new TenantsQueryContextFalso();
        tenants.ListaTenants.Add(new Domain.Tenants.Tenant("Tenant propietario de prueba"));
        await using var proveedor = new ServiceCollection()
            .AddSingleton<ITenantsQueryContext>(tenants)
            .AddSingleton(SondeoConRetrocesoTests.Doble<ITrabajoAnalisisDocumentoRepository>.Crear(m => m.Name switch
            {
                nameof(ITrabajoAnalisisDocumentoRepository.ObtenerSiguientePendienteAsync) => Task.FromResult<TrabajoAnalisisDocumento?>(trabajo),
                nameof(ITrabajoAnalisisDocumentoRepository.ReclamarSiguientePendienteAsync) => Task.FromResult<TrabajoAnalisisDocumento?>(null),
                _ => null,
            }))
            .AddSingleton(SondeoConRetrocesoTests.Doble<IUnitOfWork>.Crear(_ => null))
            .BuildServiceProvider();
        var lider = new LiderDeUnCiclo();
        using var servicio = new ProcesadorAnalisisDocumentoHostedService(
            proveedor.GetRequiredService<IServiceScopeFactory>(), lider,
            SondeoConRetrocesoTests.Doble<IAlertaOperativa>.CrearConArgumentos((m, argumentos) =>
            {
                if (m.Name == nameof(IAlertaOperativa.Emitir)) emitidas.Add((string)argumentos[0]!);
                return null;
            }),
            TimeProvider.System, NullLogger<ProcesadorAnalisisDocumentoHostedService>.Instance);

        await servicio.StartAsync(CancellationToken.None);
        await lider.CicloTerminado.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await servicio.StopAsync(CancellationToken.None);

        emitidas.Should().HaveCount(alertas);
    }

    private static async Task<(TrabajoAnalisisDocumento Trabajo, List<NotificacionUsuario> Campanas, long Contados, int Guardados)>
        ProcesarAsync(
            TipoAnalisisDocumento tipo, string? motivo, Exception? fallo = null, Documento? documento = null,
            bool documentosIlegibles = false, int horasDesdeQueSePidio = 0)
    {
        var trabajo = new TrabajoAnalisisDocumento(documento?.Id ?? Guid.NewGuid(), Guid.NewGuid(), tipo);
        typeof(TrabajoAnalisisDocumento).GetProperty(nameof(TrabajoAnalisisDocumento.CreadoEnUtc))!.SetValue(trabajo, DateTime.UtcNow.AddHours(-horasDesdeQueSePidio));
        trabajo.MarcarEnProceso();
        TrabajoAnalisisDocumento? porReclamar = trabajo;
        var campanas = new List<NotificacionUsuario>();
        var guardados = 0;

        var tenants = new TenantsQueryContextFalso();
        tenants.ListaTenants.Add(new Domain.Tenants.Tenant("Tenant propietario de prueba"));

        await using var proveedor = new ServiceCollection()
            .AddSingleton<ITenantsQueryContext>(tenants)
            .AddSingleton(SondeoConRetrocesoTests.Doble<ITrabajoAnalisisDocumentoRepository>.Crear(m =>
                m.Name == nameof(ITrabajoAnalisisDocumentoRepository.ReclamarSiguientePendienteAsync)
                    ? Task.FromResult(Interlocked.Exchange(ref porReclamar, null))
                    : null))
            .AddSingleton(SondeoConRetrocesoTests.Doble<INotificacionUsuarioRepository>.CrearConArgumentos((m, argumentos) =>
            {
                if (m.Name == nameof(INotificacionUsuarioRepository.Agregar)) campanas.Add((NotificacionUsuario)argumentos[0]!);
                return null;
            }))
            .AddSingleton(SondeoConRetrocesoTests.Doble<IUnitOfWork>.Crear(_ =>
            {
                guardados++;
                return null;
            }))
            .AddSingleton<IVerificacionIaDocumentoService>(new VerificacionFija(motivo))
            .AddSingleton<IDeteccionTrabajadoresService>(new DeteccionFija(motivo, fallo))
            .AddSingleton(SondeoConRetrocesoTests.Doble<CaeManager.Application.Documentos.ValidacionOficial.IValidacionDocumentoOficialService>.Crear(_ => null))
            .AddSingleton(SondeoConRetrocesoTests.Doble<IDocumentosQueryContext>.Crear(m =>
                documentosIlegibles ? throw new InvalidOperationException("Sin conexión.")
                : m.Name == $"get_{nameof(IDocumentosQueryContext.Documentos)}"
                    ? new TestAsyncQueryable<Documento>(new[] { documento }.OfType<Documento>().AsQueryable())
                    : null))
            .BuildServiceProvider();

        var marca = Guid.NewGuid();
        long contados = 0;
        // Antes del oyente: si lo inicializara su propio aviso, se compararía con un campo que aún no tiene valor.
        var contador = CaeManager.Application.Common.Observabilidad.DocumentosProcesados;
        using var oyente = new MeterListener
        {
            InstrumentPublished = (instrumento, l) =>
            {
                if (ReferenceEquals(instrumento, contador)) l.EnableMeasurementEvents(instrumento);
            },
        };
        oyente.SetMeasurementEventCallback<long>((_, medida, _, _) =>
        {
            if (Marca.Value == marca) Interlocked.Add(ref contados, medida);
        });
        oyente.Start();

        var lider = new LiderDeUnCiclo();
        using var servicio = new ProcesadorAnalisisDocumentoHostedService(
            proveedor.GetRequiredService<IServiceScopeFactory>(), lider, SondeoConRetrocesoTests.Doble<IAlertaOperativa>.Crear(),
            TimeProvider.System, NullLogger<ProcesadorAnalisisDocumentoHostedService>.Instance);

        Marca.Value = marca;
        await servicio.StartAsync(CancellationToken.None);
        await lider.CicloTerminado.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await servicio.StopAsync(CancellationToken.None);

        return (trabajo, campanas, Interlocked.Read(ref contados), guardados);
    }

    private sealed class VerificacionFija(string? motivo) : IVerificacionIaDocumentoService
    {
        public Task<string?> ProcesarDocumentoAsync(EncargoVerificacionIa encargo, CancellationToken cancellationToken = default) =>
            Task.FromResult(motivo);
    }

    private sealed class DeteccionFija(string? motivo, Exception? fallo) : IDeteccionTrabajadoresService
    {
        public Task<string?> ProcesarDocumentoAsync(Guid documentoId, CancellationToken cancellationToken = default) =>
            fallo is null ? Task.FromResult(motivo) : Task.FromException<string?>(fallo);
    }

    private sealed class LiderDeUnCiclo : IEleccionLiderService
    {
        public TaskCompletionSource CicloTerminado { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            try
            {
                await trabajo(cancellationToken);
                return true;
            }
            finally
            {
                CicloTerminado.TrySetResult();
            }
        }
    }
}
