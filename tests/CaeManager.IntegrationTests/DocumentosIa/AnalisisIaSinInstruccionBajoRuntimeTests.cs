using CaeManager.Application.Common;
using CaeManager.Application.Cumplimiento;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.Verificacion;
using CaeManager.Application.DocumentosIa.Common;
using CaeManager.Application.Trabajadores.Deteccion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Cumplimiento;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Notificaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.DocumentosIa;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.IntegrationTests.DocumentosIa;

/// <summary>
/// La cola de análisis con IA de principio a fin, conectada como <c>cae_app_runtime</c>, con el procesador, los servicios
/// de análisis, la comprobación de la instrucción de tratamiento y los repositorios reales. Dos Tenants propietarios con
/// los mismos trabajos: uno con la instrucción vigente y otro sin ella. Solo son dobles el proveedor de IA y el almacén
/// de archivos. La siembra y la lectura final van como propietario de la base, porque no son lo que se mide.
/// </summary>
public class AnalisisIaSinInstruccionBajoRuntimeTests
{
    private const string Dni = "12345678Z";
    private static readonly DateOnly Emision = new(2026, 9, 1);

    [Fact]
    public async Task Sin_instruccion_vigente_los_trabajos_se_descartan_sin_campana_y_los_del_otro_Tenant_propietario_se_completan()
    {
        var extraccion = new ExtraccionContada();
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(
            datosDePruebaActivos: false, serviciosAdicionales: s => RegistrarAnalisis(s, extraccion));

        var conInstruccion = new Tenant("Tenant propietario con tratamiento habilitado");
        var sinInstruccion = new Tenant("Tenant propietario sin instrucción");
        Guid solicitanteCon, solicitanteSin;
        await using (var propietarioBd = CrearContextoPropietario(arnes.CadenaPropietario))
        {
            propietarioBd.Tenants.AddRange(conInstruccion, sinInstruccion);
            await propietarioBd.SaveChangesAsync();
            solicitanteCon = await SembrarAsync(propietarioBd, conInstruccion.Id, habilitado: true);
            solicitanteSin = await SembrarAsync(propietarioBd, sinInstruccion.Id, habilitado: false);
        }

        var lider = new LiderDeUnCiclo();
        using (var procesador = new ProcesadorAnalisisDocumentoHostedService(
            arnes.Servicios.GetRequiredService<IServiceScopeFactory>(), lider, new AlertaOperativaMuda(),
            TimeProvider.System, NullLogger<ProcesadorAnalisisDocumentoHostedService>.Instance))
        {
            await procesador.StartAsync(CancellationToken.None);
            await lider.CicloTerminado.Task.WaitAsync(TimeSpan.FromMinutes(1));
            await procesador.StopAsync(CancellationToken.None);
        }

        await using var lectura = CrearContextoPropietario(arnes.CadenaPropietario);
        var trabajos = await lectura.TrabajosAnalisisDocumento.IgnoreQueryFilters().AsNoTracking().ToListAsync();
        var campanas = await lectura.NotificacionesUsuario.IgnoreQueryFilters().AsNoTracking().ToListAsync();
        var revisiones = await lectura.RevisionesIaDocumento.IgnoreQueryFilters().AsNoTracking().ToListAsync();

        trabajos.Where(t => t.TenantId == sinInstruccion.Id).Should().HaveCount(2).And.OnlyContain(
            t => t.Estado == EstadoTrabajoAnalisisDocumento.Descartado && t.MotivoDescarte!.Contains("No consta habilitado"));
        campanas.Should().NotContain(c => c.TenantId == sinInstruccion.Id || c.UsuarioDestinatarioId == solicitanteSin,
            "no se ha analizado nada que anunciar");

        trabajos.Where(t => t.TenantId == conInstruccion.Id).Should().HaveCount(2).And.OnlyContain(
            t => t.Estado == EstadoTrabajoAnalisisDocumento.Completado && t.MotivoDescarte == null,
            "una detección sin altas ni bajas también es un análisis hecho");
        campanas.Where(c => c.UsuarioDestinatarioId == solicitanteCon).Select(c => c.Titulo).Should().BeEquivalentTo(
            "Verificación automática terminada", "Detección de personal terminada");
        var empresaDelListado = await lectura.Documentos.IgnoreQueryFilters()
            .Where(d => d.TenantId == conInstruccion.Id && d.EmpresaId != null).Select(d => d.EmpresaId).SingleAsync();
        campanas.Single(c => c.Titulo == "Detección de personal terminada").UrlAccion.Should().Be(
            $"/empresas/{empresaDelListado}/deteccion-trabajadores", "la Empresa se lee con el Tenant del trabajo y RLS");

        revisiones.Should().ContainSingle().Which.TenantId.Should().Be(conInstruccion.Id);
        (await lectura.DeteccionesTrabajador.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        extraccion.Verificaciones.Should().Be(1, "el archivo del Tenant propietario sin instrucción no llega al proveedor");
        extraccion.Detecciones.Should().Be(1);
    }

    [Fact]
    public async Task Una_deteccion_completada_deja_guardadas_sus_propuestas_en_su_Tenant()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(
            datosDePruebaActivos: false, serviciosAdicionales: s => RegistrarAnalisis(s, new ExtraccionContada()));
        var propietario = new Tenant("Empresa de prueba");
        await using (var siembra = CrearContextoPropietario(arnes.CadenaPropietario))
        {
            siembra.Tenants.Add(propietario);
            await siembra.SaveChangesAsync();
            await SembrarAsync(siembra, propietario.Id, habilitado: true, solo: TipoAnalisisDocumento.DeteccionTrabajadores);
        }

        var lider = new LiderDeUnCiclo();
        using (var procesador = new ProcesadorAnalisisDocumentoHostedService(
            arnes.Servicios.GetRequiredService<IServiceScopeFactory>(), lider, new AlertaOperativaMuda(),
            TimeProvider.System, NullLogger<ProcesadorAnalisisDocumentoHostedService>.Instance))
        {
            await procesador.StartAsync(CancellationToken.None);
            await lider.CicloTerminado.Task.WaitAsync(TimeSpan.FromMinutes(1));
            await procesador.StopAsync(CancellationToken.None);
        }

        await using var lectura = CrearContextoPropietario(arnes.CadenaPropietario);
        var trabajo = await lectura.TrabajosAnalisisDocumento.IgnoreQueryFilters().SingleAsync();
        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Completado);
        var propuesta = await lectura.DeteccionesTrabajador.IgnoreQueryFilters().SingleAsync();
        propuesta.TenantId.Should().Be(propietario.Id);
        propuesta.DocumentoId.Should().Be(trabajo.DocumentoId);
        propuesta.TrabajadorExistenteId.Should().NotBeNull("la persona de la plantilla que no está en el listado es una baja propuesta");
    }

    [Theory]
    [InlineData(TipoAnalisisDocumento.VerificacionIa, false)]
    [InlineData(TipoAnalisisDocumento.DeteccionTrabajadores, false)]
    [InlineData(TipoAnalisisDocumento.VerificacionIa, true)]
    [InlineData(TipoAnalisisDocumento.DeteccionTrabajadores, true)]
    public async Task El_intento_interrumpido_queda_pendiente_hasta_que_se_confirme_el_analisis(
        TipoAnalisisDocumento tipo, bool apagado)
    {
        var corte = new InterrupcionDelGuardado(apagado);
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(
            datosDePruebaActivos: false, serviciosAdicionales: s =>
            {
                RegistrarAnalisis(s, new ExtraccionContada());
                s.ConfigureDbContext<CaeManagerDbContext>(o => o.AddInterceptors(corte));
            });
        var propietario = new Tenant("Empresa de prueba");
        await using (var siembra = CrearContextoPropietario(arnes.CadenaPropietario))
        {
            siembra.Tenants.Add(propietario);
            await siembra.SaveChangesAsync();
            await SembrarAsync(siembra, propietario.Id, habilitado: true, solo: tipo);
        }

        var lider = new LiderDeUnCiclo();
        using var procesador = new ProcesadorAnalisisDocumentoHostedService(
            arnes.Servicios.GetRequiredService<IServiceScopeFactory>(), lider, new AlertaOperativaMuda(),
            TimeProvider.System, NullLogger<ProcesadorAnalisisDocumentoHostedService>.Instance);
        await procesador.StartAsync(CancellationToken.None);
        try
        {
            Task fin = apagado ? Task.WhenAny(corte.Iniciado.Task, lider.CicloTerminado.Task) : lider.CicloTerminado.Task;
            await fin.WaitAsync(TimeSpan.FromMinutes(1));
        }
        finally
        {
            await procesador.StopAsync(CancellationToken.None);
        }

        corte.Iniciado.Task.IsCompletedSuccessfully.Should().BeTrue();
        using var _ = AmbitoTenantExplicito.Establecer(propietario.Id);
        await using var lectura = CrearContextoPropietario(arnes.CadenaPropietario);
        var trabajo = await lectura.TrabajosAnalisisDocumento.SingleAsync();
        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Pendiente);
        trabajo.Intentos.Should().Be(apagado ? 0 : 1);
        trabajo.IniciadoEnUtc.Should().BeNull();
        (await lectura.RevisionesIaDocumento.AnyAsync()).Should().BeFalse();
        (await lectura.DeteccionesTrabajador.AnyAsync()).Should().BeFalse();
        (await lectura.NotificacionesUsuario.AnyAsync()).Should().BeFalse();
    }

    private sealed class InterrupcionDelGuardado(bool apagado) : SaveChangesInterceptor
    {
        public TaskCompletionSource Iniciado { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context is { } contexto
                && contexto.ChangeTracker.Entries().Any(e =>
                    e.State == EntityState.Added && e.Entity is RevisionIaDocumento or DeteccionTrabajador)
                && Iniciado.TrySetResult())
            {
                if (apagado)
                    await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
                throw new InvalidOperationException("Primer guardado del análisis interrumpido.");
            }
            return result;
        }
    }

    /// <summary>
    /// Un Documento de Trabajador y otro de Empresa, con los trabajos elegidos y, si <paramref name="habilitado"/>,
    /// la instrucción vigente. Devuelve el usuario que los subió.
    /// </summary>
    private static async Task<Guid> SembrarAsync(
        CaeManagerDbContext contexto, Guid tenantId, bool habilitado, TipoAnalisisDocumento? solo = null)
    {
        using var _ = AmbitoTenantExplicito.Establecer(tenantId);
        var solicitanteId = Guid.NewGuid();

        if (habilitado)
            contexto.InstruccionesTratamientoIaTenantPropietario.Add(new InstruccionTratamientoIaTenantPropietario(
                "1.0", "1.0", DateTime.UtcNow, OrigenInstruccionTratamientoIa.AltaManualPlataforma, Guid.NewGuid()));

        var empresa = new Empresa("Empresa de prueba S.L.", "B10380186");
        contexto.Empresas.Add(empresa);
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Ana", "Gómez", Dni);
        contexto.Trabajadores.Add(trabajador);
        if (solo == TipoAnalisisDocumento.DeteccionTrabajadores)
            contexto.Trabajadores.Add(Trabajador.DeEmpresa(empresa.Id, "Persona", "Ausente", "00000000T"));

        var apto = new TipoDocumento("Apto de prueba", 12, aplicaVencimientoAutomatico: true, orden: 1,
            AmbitoAplicacion.Trabajador, requerido: RequisitoDocumental.Si);
        var listado = new TipoDocumento("Listado de prueba", 1, aplicaVencimientoAutomatico: true, orden: 2,
            AmbitoAplicacion.Empresa, requerido: RequisitoDocumental.Si);
        contexto.TiposDocumento.AddRange(apto, listado);
        await contexto.SaveChangesAsync();

        // Sin clasificar, un Tipo de Documento nace como categoría especial de salud, y el disparador
        // proteger_lectura_ia_inicial_salud (migración ProtegeLecturaIaInicialSalud) apaga en la INSERT la lectura, la
        // verificación y la detección, sea cual sea lo que traiga la entidad. El Tenant propietario las enciende después,
        // por tipo (DPA 16.4): así se siembra, como en VerificacionIaTardiaBajoRuntimeTests.
        apto.EstablecerLecturaIaActiva(true);
        apto.EstablecerVerificacionIaActiva(true);
        listado.EstablecerLecturaIaActiva(true);
        listado.EstablecerDeteccionTrabajadoresActiva(true);
        await contexto.SaveChangesAsync();

        var deTrabajador = Documento.DeTrabajador(trabajador.Id, apto.Id, Emision, VigenciaDocumento.NoCaduca, "apto.pdf");
        var deEmpresa = Documento.DeEmpresa(empresa.Id, listado.Id, Emision, VigenciaDocumento.NoCaduca, "listado.pdf");
        contexto.Documentos.AddRange(deTrabajador, deEmpresa);
        await contexto.SaveChangesAsync();

        if (solo is null or TipoAnalisisDocumento.VerificacionIa)
            contexto.TrabajosAnalisisDocumento.Add(new TrabajoAnalisisDocumento(
                deTrabajador.Id, solicitanteId, TipoAnalisisDocumento.VerificacionIa, deTrabajador.Version));
        if (solo is null or TipoAnalisisDocumento.DeteccionTrabajadores)
            contexto.TrabajosAnalisisDocumento.Add(new TrabajoAnalisisDocumento(
                deEmpresa.Id, solicitanteId, TipoAnalisisDocumento.DeteccionTrabajadores));
        await contexto.SaveChangesAsync();
        return solicitanteId;
    }

    /// <summary>
    /// Lo que el arnés no registra. Los servicios se construyen a mano con el <c>DbContext</c> de runtime del ámbito, como
    /// en <c>VerificacionIaTardiaBajoRuntimeTests</c>.
    /// </summary>
    private static void RegistrarAnalisis(IServiceCollection servicios, ExtraccionContada extraccion)
    {
        servicios.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        servicios.AddScoped<IDocumentosQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        servicios.AddScoped<ITrabajoAnalisisDocumentoRepository, TrabajoAnalisisDocumentoRepository>();
        servicios.AddScoped<INotificacionUsuarioRepository, NotificacionUsuarioRepository>();
        servicios.AddScoped<IInstruccionTratamientoIaService>(sp =>
        {
            var contexto = sp.GetRequiredService<CaeManagerDbContext>();
            return new InstruccionTratamientoIaService(
                new InstruccionTratamientoIaTenantPropietarioRepository(contexto), new SubencargadoRepository(contexto));
        });
        servicios.AddSingleton<IPresupuestoMemoriaDocumentos>(new PresupuestoMemoriaDocumentos(
            Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System));

        servicios.AddScoped<IVerificacionIaDocumentoService>(sp =>
        {
            var contexto = sp.GetRequiredService<CaeManagerDbContext>();
            var tenant = sp.GetRequiredService<ITenantActual>();
            return new VerificacionIaDocumentoService(
                contexto, contexto, contexto, contexto, new AlmacenamientoFalso(), extraccion,
                new RevisionIaDocumentoRepository(contexto), new AuditoriaExtraccionIaRepository(contexto),
                sp.GetRequiredService<IInstruccionTratamientoIaService>(), tenant,
                new TransaccionDocumentoBloqueado(contexto, tenant), contexto, sp.GetRequiredService<IPresupuestoMemoriaDocumentos>());
        });
        servicios.AddScoped<IDeteccionTrabajadoresService>(sp =>
        {
            var contexto = sp.GetRequiredService<CaeManagerDbContext>();
            return new DeteccionTrabajadoresService(
                contexto, contexto, contexto, contexto, new AlmacenamientoFalso(), extraccion,
                new DeteccionTrabajadorRepository(contexto), new NotificacionUsuarioRepository(contexto),
                sp.GetRequiredService<IInstruccionTratamientoIaService>(), sp.GetRequiredService<ITenantActual>(), contexto,
                sp.GetRequiredService<IPresupuestoMemoriaDocumentos>());
        });
    }

    private static CaeManagerDbContext CrearContextoPropietario(string cadena)
    {
        var tenant = new TenantPorAmbito();
        return new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>()
                .UseNpgsql(cadena, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
                .AddInterceptors(new TenantSelladoInterceptor(tenant))
                .Options,
            new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class TenantPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }

    /// <summary>Lo que devolvería el proveedor: todo coincide y el listado trae a la única persona de la plantilla.</summary>
    private sealed class ExtraccionContada : IExtraccionMetadatosDocumentoIaService, IExtraccionTrabajadoresIaService
    {
        public int Verificaciones { get; private set; }
        public int Detecciones { get; private set; }

        public Task<Result<MetadatosDocumentoExtraidosDto>> ExtraerAsync(
            byte[] contenidoPdf, string nombreTipoDocumento, Guid? documentoId = null, CancellationToken cancellationToken = default)
        {
            Verificaciones++;
            return Task.FromResult(Result.Exito(new MetadatosDocumentoExtraidosDto(
                nombreTipoDocumento, Emision, null, true, 99, null, new ContrasteTextoDocumentoDto(false, false, [Emision]),
                NombreTitularDetectado: "GÓMEZ, ANA")));
        }

        public Task<Result<IReadOnlyList<TrabajadorExtraidoDto>>> ExtraerAsync(
            byte[] contenidoPdf, CancellationToken cancellationToken = default, Guid? documentoId = null)
        {
            Detecciones++;
            return Task.FromResult(Result.Exito<IReadOnlyList<TrabajadorExtraidoDto>>([new TrabajadorExtraidoDto("Ana", "Gómez", Dni)]));
        }
    }

    private sealed class AlmacenamientoFalso : IFileStorageService
    {
        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            Task.FromResult("falso.pdf");

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream>(new MemoryStream([1, 2, 3]));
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

    private sealed class AlertaOperativaMuda : IAlertaOperativa
    {
        public void Emitir(string mensaje, NivelAlertaOperativa nivel) { }

        public void CapturarExcepcion(Exception excepcion) { }

        public void DejarMigaDePan(string mensaje) { }

        public IDisposable IniciarAmbitoDeCaptura() => new MemoryStream();
    }
}
