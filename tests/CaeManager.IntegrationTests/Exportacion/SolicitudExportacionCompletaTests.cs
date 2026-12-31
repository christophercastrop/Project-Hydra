using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Exportacion;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Exportacion;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Exportacion;
using CaeManager.Infrastructure.FileStorage;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using ICSharpCode.SharpZipLib.Zip;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.IntegrationTests.Exportacion;

/// <summary>
/// La exportación completa en autoservicio contra PostgreSQL (#2008, D-8): la RLS de la tabla nueva bajo
/// <c>cae_app_runtime</c>, el candado por Tenant que deja una sola solicitud de dos concurrentes, el índice único
/// parcial de respaldo y el servicio de fondo que genera el zip bajo la RLS del Tenant propietario y borra la
/// contraseña en el mismo guardado que la marca lista.
/// </summary>
public class SolicitudExportacionCompletaTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly string _carpetaZips = Path.Combine(Path.GetTempPath(), "exportaciones-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _administradorId = Guid.NewGuid();
    private Guid _tenantA;
    private Guid _tenantB;

    public async Task InitializeAsync()
    {
        await using var propietario = CrearPropietario(null);
        await propietario.Database.MigrateAsync();
        var tenantA = new Tenant("Tenant propietario que exporta");
        var tenantB = new Tenant("Tenant propietario ajeno");
        propietario.Tenants.AddRange(tenantA, tenantB);
        await propietario.SaveChangesAsync();
        (_tenantA, _tenantB) = (tenantA.Id, tenantB.Id);
    }

    public async Task DisposeAsync()
    {
        if (Directory.Exists(_carpetaZips))
            Directory.Delete(_carpetaZips, recursive: true);
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);
    }

    // ---- RLS ----

    [Fact]
    public async Task La_consulta_conserva_el_zip_anterior_pero_no_el_historial_de_fallos_ni_filas_de_otro_Tenant()
    {
        var ahora = InstanteRedondo();
        var lista = await SembrarAsync(_tenantA, ahora.AddDays(-2), s =>
        {
            s.MarcarEnCurso(ahora.AddDays(-2));
            s.MarcarLista($"{_tenantA:N}/x.zip", 1, ahora.AddDays(-2));
        });
        await SembrarAsync(_tenantA, ahora.AddDays(-1),
            s => s.MarcarFallida(GeneradorExportacionCompletaHostedService.MotivoSinEspacio, ahora.AddDays(-1)));
        var reciente = await SembrarAsync(_tenantA, ahora, _ => { });
        await SembrarAsync(_tenantB, ahora.AddSeconds(1), _ => { });

        using var ambito = AmbitoTenantExplicito.Establecer(_tenantA);
        await using var runtime = CrearRuntime();
        var filas = await new SolicitudExportacionCompletaRepository(runtime).ListarActualesAsync();

        filas.Select(f => f.Id).Should().Equal(reciente, lista);
    }

    [Fact]
    public async Task El_resultado_de_transferencia_no_se_guarda_en_una_transaccion_ajena_ni_con_otros_cambios()
    {
        using var ambito = AmbitoTenantExplicito.Establecer(_tenantA);
        await using var runtime = CrearRuntime();
        var repositorio = new SolicitudExportacionCompletaRepository(runtime);
        var registro = AuditoriaExportacionCompleta.DelActor(ActorAuditoria.Normal(_administradorId),
            Guid.NewGuid(), AuditoriaExportacionCompleta.FaseTransferencia);

        await using (var transaccion = await runtime.Database.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => repositorio.GuardarResultadoTransferenciaAsync(registro, default));
            runtime.Entry(registro).State.Should().Be(EntityState.Detached);
            await transaccion.RollbackAsync();
        }

        var solicitud = new SolicitudExportacionCompleta(_administradorId, "protegida", DateTime.UtcNow);
        runtime.SolicitudesExportacionCompleta.Add(solicitud);
        await Assert.ThrowsAsync<InvalidOperationException>(() => repositorio.GuardarResultadoTransferenciaAsync(registro, default));
        runtime.Entry(registro).State.Should().Be(EntityState.Detached);
        runtime.Entry(solicitud).State.Should().Be(EntityState.Added);
    }

    [Fact]
    public async Task Bajo_runtime_un_Tenant_no_ve_las_solicitudes_de_otro_ni_saltando_el_filtro()
    {
        Guid solicitudId;
        using (AmbitoTenantExplicito.Establecer(_tenantA))
        {
            await using var runtimeA = CrearRuntime();
            var solicitud = new SolicitudExportacionCompleta(_administradorId, "protegida", DateTime.UtcNow);
            runtimeA.SolicitudesExportacionCompleta.Add(solicitud);
            await runtimeA.SaveChangesAsync();
            solicitudId = solicitud.Id;
            (await runtimeA.SolicitudesExportacionCompleta.CountAsync()).Should().Be(1);
        }

        using (AmbitoTenantExplicito.Establecer(_tenantB))
        {
            await using var runtimeB = CrearRuntime();
            (await runtimeB.SolicitudesExportacionCompleta.IgnoreQueryFilters().AnyAsync(s => s.Id == solicitudId))
                .Should().BeFalse("la política aislamiento_tenant oculta la fila de otro Tenant");
            (await runtimeB.Database.ExecuteSqlAsync(
                    $"UPDATE \"SolicitudesExportacionCompleta\" SET \"MotivoFallo\" = 'ajeno' WHERE \"Id\" = {solicitudId}"))
                .Should().Be(0, "tampoco la puede modificar");
        }
    }

    // ---- Una cada 24 horas por Tenant ----

    [Fact]
    public async Task Dos_solicitudes_concurrentes_del_mismo_Tenant_dejan_una_sola()
    {
        await using var testigo = CrearPropietario(_tenantA);
        await using var circuitoUno = CrearPropietario(_tenantA);
        await using var circuitoDos = CrearPropietario(_tenantA);

        var transaccionTestigo = await TomarCandadoAsync(testigo, _tenantA);
        var uno = Solicitud(circuitoUno, _tenantA).Handle(new SolicitarExportacionCompletaCommand(), CancellationToken.None);
        var dos = Solicitud(circuitoDos, _tenantA).Handle(new SolicitarExportacionCompletaCommand(), CancellationToken.None);

        (await EsperanElCandadoAsync(_tenantA, 2, uno, dos))
            .Should().BeTrue("las dos solicitudes esperan el candado del Tenant antes de contar las de las últimas 24 horas");
        await transaccionTestigo.CommitAsync();

        var resultados = await Task.WhenAll(uno, dos);

        resultados.Count(r => r.EsExitoso).Should().Be(1);
        resultados.Single(r => r.EsFallido).Error.Codigo
            .Should().Be(ErroresSolicitudExportacionCompleta.UnaCadaVeinticuatroHoras.Codigo);
        await using var lectura = CrearPropietario(_tenantA);
        (await lectura.SolicitudesExportacionCompleta.IgnoreQueryFilters().CountAsync(s => s.TenantId == _tenantA)).Should().Be(1);
        (await lectura.RegistrosAuditoria.IgnoreQueryFilters()
                .CountAsync(r => r.EntidadTipo == AuditoriaExportacionCompleta.EntidadTipo && r.TenantId == _tenantA))
            .Should().Be(1, "solo la solicitud registrada deja su fila de auditoría");
    }

    [Fact]
    public async Task Las_solicitudes_de_dos_Tenants_no_se_bloquean()
    {
        await using var testigo = CrearPropietario(_tenantA);
        await using var circuitoB = CrearPropietario(_tenantB);

        var transaccionTestigo = await TomarCandadoAsync(testigo, _tenantA);
        var deB = Solicitud(circuitoB, _tenantB).Handle(new SolicitarExportacionCompletaCommand(), CancellationToken.None);

        (await Task.WhenAny(deB, Task.Delay(TimeSpan.FromSeconds(30)))).Should().BeSameAs(deB, "el candado de A no detiene a B");
        (await deB).EsExitoso.Should().BeTrue();
        await transaccionTestigo.RollbackAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sin_finalizar_tras_25_horas_se_rechaza_antes_del_indice_y_solo_en_su_Tenant(bool enCurso)
    {
        var inicio = DateTime.UtcNow.AddHours(-25);
        var id = await SembrarAsync(_tenantA, inicio, s =>
        {
            if (enCurso) s.MarcarEnCurso(inicio);
        });
        await using var contexto = CrearPropietario(_tenantA);
        var otra = await Solicitud(contexto, _tenantA).Handle(new SolicitarExportacionCompletaCommand(), CancellationToken.None);
        otra.Error.Should().Be(ErroresSolicitudExportacionCompleta.EnPreparacion);

        using (AmbitoTenantExplicito.Establecer(_tenantA))
        {
            await using var runtime = CrearRuntime();
            var repositorio = new SolicitudExportacionCompletaRepository(runtime);
            (await repositorio.ListarActualesAsync()).Should().ContainSingle().Which.Id.Should().Be(id);
            (await repositorio.ExisteSinFinalizarAsync()).Should().BeTrue();
        }
        using (AmbitoTenantExplicito.Establecer(_tenantB))
        {
            await using var runtime = CrearRuntime();
            var repositorio = new SolicitudExportacionCompletaRepository(runtime);
            (await repositorio.ListarActualesAsync()).Should().BeEmpty();
            (await repositorio.ExisteSinFinalizarAsync()).Should().BeFalse();
        }
    }

    [Fact]
    public async Task El_indice_unico_parcial_impide_dos_solicitudes_vivas_del_mismo_Tenant_sin_el_candado()
    {
        await using var contexto = CrearPropietario(_tenantA);
        contexto.SolicitudesExportacionCompleta.Add(new SolicitudExportacionCompleta(_administradorId, "p1", DateTime.UtcNow));
        await contexto.SaveChangesAsync();

        contexto.SolicitudesExportacionCompleta.Add(new SolicitudExportacionCompleta(_administradorId, "p2", DateTime.UtcNow));
        var guardar = () => contexto.SaveChangesAsync();

        (await guardar.Should().ThrowAsync<DbUpdateException>())
            .WithInnerException<Npgsql.PostgresException>()
            .Which.SqlState.Should().Be("23505");
    }

    // ---- Servicio de fondo bajo la RLS del Tenant propietario ----

    [Fact]
    public async Task El_servicio_de_fondo_genera_el_zip_bajo_runtime_borra_la_contrasena_y_audita_cada_fase()
    {
        var protector = new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider());
        const string contrasena = "contrasena-de-prueba-del-zip";
        Guid solicitudId;
        using (AmbitoTenantExplicito.Establecer(_tenantA))
        {
            await using var runtimeA = CrearRuntime();
            var solicitud = new SolicitudExportacionCompleta(_administradorId, protector.Proteger(contrasena), DateTime.UtcNow);
            runtimeA.SolicitudesExportacionCompleta.Add(solicitud);
            await runtimeA.SaveChangesAsync();
            solicitudId = solicitud.Id;
        }

        var (servicio, almacen) = CrearServicio(protector);
        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        SolicitudExportacionCompleta lista;
        using (AmbitoTenantExplicito.Establecer(_tenantA))
        {
            await using var runtimeA = CrearRuntime();
            lista = await runtimeA.SolicitudesExportacionCompleta.AsNoTracking().SingleAsync(s => s.Id == solicitudId);
            var fases = await runtimeA.RegistrosAuditoria.AsNoTracking()
                .Where(r => r.EntidadTipo == AuditoriaExportacionCompleta.EntidadTipo && r.EntidadId == solicitudId)
                .Select(r => r.DatosDespues!).ToListAsync();
            fases.Should().ContainSingle(f => f.Contains(AuditoriaExportacionCompleta.FaseLista));
            fases.Should().OnlyContain(f => !f.Contains(contrasena));
        }

        lista.Estado.Should().Be(EstadoSolicitudExportacionCompleta.Lista);
        lista.ContrasenaProtegida.Should().BeNull("la contraseña se borra en el mismo guardado que marca la solicitud lista");
        lista.CaducaEnUtc.Should().Be(lista.DisponibleEnUtc + SolicitudExportacionCompleta.Vigencia);
        lista.TamanoBytes.Should().BeGreaterThan(0);

        await using var flujo = await almacen.AbrirAsync(_tenantA, lista.UbicacionFichero!);
        using var zip = new ZipFile(flujo, leaveOpen: false) { Password = contrasena };
        var todo = new StringBuilder();
        foreach (var entrada in zip.Cast<ZipEntry>())
        {
            entrada.IsCrypted.Should().BeTrue();
            using var lector = new StreamReader(zip.GetInputStream(entrada));
            todo.Append(await lector.ReadToEndAsync());
        }
        todo.ToString().Should().Contain("Tenant propietario que exporta")
            .And.NotContain("Tenant propietario ajeno")
            .And.NotContain("ContrasenaProtegida");

        // Otro Tenant no abre la ubicación de A.
        var ajena = () => almacen.AbrirAsync(_tenantB, lista.UbicacionFichero!);
        await ajena.Should().ThrowAsync<FileNotFoundException>();
    }

    [Fact]
    public async Task El_barrido_borra_el_fichero_caducado_y_la_marca_caducada()
    {
        var protector = new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider());
        var reloj = new RelojAjustable(DateTimeOffset.UtcNow);
        Guid solicitudId;
        using (AmbitoTenantExplicito.Establecer(_tenantA))
        {
            await using var runtimeA = CrearRuntime();
            var solicitud = new SolicitudExportacionCompleta(_administradorId, protector.Proteger("contrasena-de-prueba-del-barrido"), reloj.GetUtcNow().UtcDateTime);
            runtimeA.SolicitudesExportacionCompleta.Add(solicitud);
            await runtimeA.SaveChangesAsync();
            solicitudId = solicitud.Id;
        }

        var (servicio, almacen) = CrearServicio(protector, reloj);
        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);
        var ubicacion = AlmacenExportacionesCompletasEnDisco.UbicacionPara(_tenantA, solicitudId);
        (await almacen.AbrirAsync(_tenantA, ubicacion)).Dispose();

        reloj.Avanzar(SolicitudExportacionCompleta.Vigencia + TimeSpan.FromMinutes(1));
        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        using (AmbitoTenantExplicito.Establecer(_tenantA))
        {
            await using var runtimeA = CrearRuntime();
            var caducada = await runtimeA.SolicitudesExportacionCompleta.AsNoTracking().SingleAsync(s => s.Id == solicitudId);
            caducada.Estado.Should().Be(EstadoSolicitudExportacionCompleta.Caducada);
            caducada.UbicacionFichero.Should().BeNull();
            (await runtimeA.RegistrosAuditoria.AsNoTracking()
                    .CountAsync(r => r.EntidadId == solicitudId && r.DatosDespues!.Contains(AuditoriaExportacionCompleta.FaseCaducada)))
                .Should().Be(1);
        }
        var abrir = () => almacen.AbrirAsync(_tenantA, ubicacion);
        await abrir.Should().ThrowAsync<FileNotFoundException>("el barrido borró el fichero");
    }

    // ---- Límite de una cada 24 horas: el predicado del repositorio contra PostgreSQL ----

    [Fact]
    public async Task El_limite_de_24_horas_cuenta_las_fallidas_y_no_las_de_otro_Tenant()
    {
        // OWASP API4:2023: una fallida también cuenta; si no, un fallo repetible abriría reintentos sin límite.
        var t0 = InstanteRedondo();
        await SembrarAsync(_tenantA, t0, s => s.MarcarFallida(GeneradorExportacionCompletaHostedService.MotivoSinEspacio, t0));

        using (AmbitoTenantExplicito.Establecer(_tenantA))
        {
            await using var runtimeA = CrearRuntime();
            (await new SolicitudExportacionCompletaRepository(runtimeA).ExisteRegistradaDesdeAsync(t0.AddHours(-1)))
                .Should().BeTrue("una fallida en las últimas 24 horas cuenta para el límite");
        }
        using (AmbitoTenantExplicito.Establecer(_tenantB))
        {
            await using var runtimeB = CrearRuntime();
            (await new SolicitudExportacionCompletaRepository(runtimeB).ExisteRegistradaDesdeAsync(t0.AddHours(-1)))
                .Should().BeFalse("la fallida de otro Tenant no se ve ni cuenta");
        }
    }

    [Fact]
    public async Task Tras_una_fallida_por_sin_espacio_el_Tenant_no_puede_pedir_otra_hasta_pasadas_24_horas()
    {
        var protector = new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider());
        var id = await SembrarAsync(_tenantA, DateTime.UtcNow, _ => { }, protector.Proteger("contrasena-de-prueba-del-reintento"));
        var (servicio, _) = CrearServicio(protector, espacioLibreMinimo: long.MaxValue);
        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);
        (await LeerAsync(_tenantA, id)).Estado.Should().Be(EstadoSolicitudExportacionCompleta.Fallida);

        await using var circuito = CrearPropietario(_tenantA);
        var reintento = await Solicitud(circuito, _tenantA).Handle(new SolicitarExportacionCompletaCommand(), CancellationToken.None);

        reintento.Error.Codigo.Should().Be(ErroresSolicitudExportacionCompleta.UnaCadaVeinticuatroHoras.Codigo,
            "la fallida cuenta para el límite de una cada 24 horas");
        await using var lectura = CrearPropietario(_tenantA);
        (await lectura.SolicitudesExportacionCompleta.IgnoreQueryFilters().CountAsync(s => s.TenantId == _tenantA)).Should().Be(1);
    }

    [Fact]
    public async Task El_limite_de_24_horas_cuenta_una_caducada_y_es_estricto_en_el_borde()
    {
        var t0 = InstanteRedondo();
        await SembrarAsync(_tenantA, t0, s =>
        {
            s.MarcarEnCurso(t0);
            s.MarcarLista($"{_tenantA:N}/x.zip", 1, t0);
            s.MarcarCaducada(t0 + SolicitudExportacionCompleta.Vigencia);
        });

        using (AmbitoTenantExplicito.Establecer(_tenantA))
        {
            await using var runtimeA = CrearRuntime();
            var repositorio = new SolicitudExportacionCompletaRepository(runtimeA);
            (await repositorio.ExisteRegistradaDesdeAsync(t0.AddSeconds(-1)))
                .Should().BeTrue("una entregada cuenta para el límite aunque haya caducado");
            (await repositorio.ExisteRegistradaDesdeAsync(t0))
                .Should().BeFalse("la pedida justo en el instante desde el que se cuenta (hace exactamente 24 h) ya no bloquea");
            (await repositorio.ExisteRegistradaDesdeAsync(t0.AddSeconds(1)))
                .Should().BeFalse("la pedida antes de la ventana no cuenta");
        }
    }

    // ---- Estancadas ----

    [Fact]
    public async Task Una_en_curso_falla_por_estancada_solo_pasado_el_umbral()
    {
        var t0 = InstanteRedondo();
        var reloj = new RelojAjustable(new DateTimeOffset(t0 + GeneradorExportacionCompletaHostedService.UmbralEstancada));
        // Pedida mucho antes de reclamarla: el umbral cuenta desde que empezó a generarse, no desde que se pidió.
        var id = await SembrarAsync(_tenantA, t0 - TimeSpan.FromHours(5), s => s.MarcarEnCurso(t0));
        var (servicio, _) = CrearServicio(new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider()), reloj);

        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);
        (await LeerAsync(_tenantA, id)).Estado.Should().Be(EstadoSolicitudExportacionCompleta.EnCurso,
            "justo en el umbral desde que empezó todavía no se da por muerta, aunque se pidiera hace más");

        reloj.Avanzar(TimeSpan.FromSeconds(1));
        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        var fallida = await LeerAsync(_tenantA, id);
        fallida.Estado.Should().Be(EstadoSolicitudExportacionCompleta.Fallida);
        fallida.MotivoFallo.Should().Be(GeneradorExportacionCompletaHostedService.MotivoEstancada);
        fallida.ContrasenaProtegida.Should().BeNull();
        (await FasesAsync(_tenantA, id)).Should().ContainSingle(f =>
            f.Contains(AuditoriaExportacionCompleta.FaseFallida) && f.Contains(GeneradorExportacionCompletaHostedService.MotivoEstancada));
    }

    [Fact]
    public async Task Una_pendiente_que_espero_su_turno_mas_de_los_umbrales_se_genera_y_no_falla()
    {
        var protector = new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider());
        var t0 = InstanteRedondo();
        var reloj = new RelojAjustable(new DateTimeOffset(t0 + GeneradorExportacionCompletaHostedService.UmbralPendienteSinReclamar + TimeSpan.FromHours(1)));
        var id = await SembrarAsync(_tenantA, t0, _ => { }, protector.Proteger("contrasena-de-prueba-del-turno"));
        var (servicio, _) = CrearServicio(protector, reloj);

        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        (await LeerAsync(_tenantA, id)).Estado.Should().Be(EstadoSolicitudExportacionCompleta.Lista,
            "el líder recorre los Tenants en serie: la espera hasta su turno no la hace estancada, y se reclama antes de mirarlo");
    }

    [Fact]
    public async Task Una_pendiente_que_no_se_puede_reclamar_falla_solo_pasado_su_umbral()
    {
        var t0 = InstanteRedondo();
        var reloj = new RelojAjustable(new DateTimeOffset(t0 + GeneradorExportacionCompletaHostedService.UmbralPendienteSinReclamar));
        var id = await SembrarAsync(_tenantA, t0, _ => { });
        var (servicio, _) = CrearServicio(new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider()), reloj);

        // Otra transacción tiene la fila: FOR UPDATE SKIP LOCKED no la reclama.
        await using var otro = CrearPropietario(_tenantA);
        await using var bloqueo = await otro.Database.BeginTransactionAsync();
        await otro.Database.ExecuteSqlAsync($"SELECT 1 FROM \"SolicitudesExportacionCompleta\" WHERE \"Id\" = {id} FOR UPDATE");

        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);
        (await LeerAsync(_tenantA, id)).Estado.Should().Be(EstadoSolicitudExportacionCompleta.Pendiente,
            "justo en el umbral todavía no se da por fallida");

        reloj.Avanzar(TimeSpan.FromSeconds(1));
        var vuelta = servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);
        (await EsperaUnBloqueoDeFilaAsync(vuelta)).Should().BeTrue(
            "pasado el umbral, tras no poder reclamarla, intenta marcarla fallida y espera a la transacción que la tiene");
        await bloqueo.RollbackAsync();
        await vuelta;

        var fallida = await LeerAsync(_tenantA, id);
        fallida.Estado.Should().Be(EstadoSolicitudExportacionCompleta.Fallida);
        fallida.MotivoFallo.Should().Be(GeneradorExportacionCompletaHostedService.MotivoEstancada);
        fallida.ContrasenaProtegida.Should().BeNull();
        (await FasesAsync(_tenantA, id)).Should().ContainSingle(f => f.Contains(AuditoriaExportacionCompleta.FaseFallida));
    }

    // ---- La estrategia de reintentos de producción ----

    [Fact]
    public async Task Con_reintentos_y_sin_ningun_fallo_la_exportacion_se_genera()
    {
        // Producción activa EnableRetryOnFailure siempre: generar dentro de su estrategia de ejecución tiene que
        // funcionar también cuando no falla nada.
        var protector = new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider());
        var id = await SembrarAsync(_tenantA, DateTime.UtcNow, _ => { }, protector.Proteger("contrasena-de-prueba-con-reintentos"));
        var (servicio, _) = CrearServicio(protector, conReintentos: true);

        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        (await LeerAsync(_tenantA, id)).Estado.Should().Be(EstadoSolicitudExportacionCompleta.Lista);
        FicherosDe(_tenantA).Should().ContainSingle();
        (await FasesAsync(_tenantA, id)).Should().ContainSingle(f => f.Contains(AuditoriaExportacionCompleta.FaseLista));
    }

    // ---- El COMMIT del reclamo se guarda y se pierde la respuesta ----
    // Con EnableRetryOnFailure, como en producción: sin él no hay segundo intento que pueda reconocer la solicitud.

    [Fact]
    public async Task Si_el_reclamo_se_confirma_y_se_pierde_la_respuesta_la_exportacion_se_genera_en_la_misma_vuelta()
    {
        var protector = new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider());
        var t0 = InstanteRedondo();
        var reloj = new RelojAjustable(new DateTimeOffset(t0));
        var id = await SembrarAsync(_tenantA, t0, _ => { }, protector.Proteger("contrasena-de-prueba-del-reclamo"));
        // El reloj avanza entre el COMMIT y el reintento: la solicitud recuperada tiene que renovar su inicio.
        var commits = new CommitsDelReclamo
        {
            TrasConfirmar = intento =>
            {
                if (intento != 1) return Task.CompletedTask;
                reloj.Avanzar(TimeSpan.FromMinutes(1));
                return SinRespuesta();
            },
        };
        var (servicio, _) = CrearServicio(protector, reloj, interceptor: commits, conReintentos: true);

        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        commits.Perdidos.Should().Equal(1);
        commits.Intentos.Should().Equal(EstadoSolicitudExportacionCompleta.EnCurso, EstadoSolicitudExportacionCompleta.EnCurso);
        var lista = await LeerAsync(_tenantA, id);
        lista.Estado.Should().Be(EstadoSolicitudExportacionCompleta.Lista);
        lista.IniciadaEnUtc.Should().Be(t0.AddMinutes(1));
        FicherosDe(_tenantA).Should().ContainSingle();
        (await FasesAsync(_tenantA, id)).Should().ContainSingle(f => f.Contains(AuditoriaExportacionCompleta.FaseLista));
    }

    [Fact]
    public async Task Si_la_renovacion_tambien_se_confirma_sin_respuesta_la_solicitud_sigue_reconociendose()
    {
        var protector = new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider());
        var t0 = InstanteRedondo();
        var reloj = new RelojAjustable(new DateTimeOffset(t0));
        var id = await SembrarAsync(_tenantA, t0, _ => { }, protector.Proteger("contrasena-de-prueba-del-reclamo"));
        var commits = new CommitsDelReclamo
        {
            TrasConfirmar = intento =>
            {
                if (intento > 2) return Task.CompletedTask;
                reloj.Avanzar(TimeSpan.FromMinutes(1));
                return SinRespuesta();
            },
        };
        var (servicio, _) = CrearServicio(protector, reloj, interceptor: commits, conReintentos: true);

        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        commits.Perdidos.Should().Equal(1, 2);
        commits.Intentos.Should().Equal(
            EstadoSolicitudExportacionCompleta.EnCurso, EstadoSolicitudExportacionCompleta.EnCurso,
            EstadoSolicitudExportacionCompleta.EnCurso);
        var lista = await LeerAsync(_tenantA, id);
        lista.Estado.Should().Be(EstadoSolicitudExportacionCompleta.Lista);
        lista.IniciadaEnUtc.Should().Be(t0.AddMinutes(2));
        FicherosDe(_tenantA).Should().ContainSingle();
    }

    [Fact]
    public async Task Si_el_primer_COMMIT_del_reclamo_no_llega_y_el_segundo_queda_sin_respuesta_se_genera()
    {
        var protector = new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider());
        var id = await SembrarAsync(_tenantA, DateTime.UtcNow, _ => { }, protector.Proteger("contrasena-de-prueba-del-reclamo"));
        var commits = new CommitsDelReclamo
        {
            AntesDeConfirmar = intento =>
            {
                if (intento == 1) throw new TimeoutException("Fallo transitorio antes de enviar el primer COMMIT.");
            },
            TrasConfirmar = intento => intento == 2 ? SinRespuesta() : Task.CompletedTask,
        };
        var (servicio, _) = CrearServicio(protector, interceptor: commits, conReintentos: true);

        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        commits.Perdidos.Should().Equal(2);
        commits.Intentos.Should().Equal(
            EstadoSolicitudExportacionCompleta.EnCurso, EstadoSolicitudExportacionCompleta.EnCurso,
            EstadoSolicitudExportacionCompleta.EnCurso);
        (await LeerAsync(_tenantA, id)).Estado.Should().Be(EstadoSolicitudExportacionCompleta.Lista);
        FicherosDe(_tenantA).Should().ContainSingle();
    }

    [Fact]
    public async Task Si_el_reclamo_no_se_puede_entregar_vuelve_a_pendiente_y_la_vuelta_siguiente_la_genera()
    {
        var protector = new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider());
        var protegida = protector.Proteger("contrasena-de-prueba-del-reclamo");
        var id = await SembrarAsync(_tenantA, DateTime.UtcNow, _ => { }, protegida);
        // Un fallo que la estrategia de ejecución no reintenta, ya confirmado el reclamo.
        var commits = new CommitsDelReclamo
        {
            TrasConfirmar = intento => intento == 1
                ? throw new InvalidOperationException("Fallo no transitorio tras confirmar.")
                : Task.CompletedTask,
        };
        var (servicio, _) = CrearServicio(protector, interceptor: commits, conReintentos: true);

        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        commits.Perdidos.Should().Equal(1);
        commits.Intentos.Should().Equal(EstadoSolicitudExportacionCompleta.EnCurso, EstadoSolicitudExportacionCompleta.Pendiente);
        var devuelta = await LeerAsync(_tenantA, id);
        devuelta.Estado.Should().Be(EstadoSolicitudExportacionCompleta.Pendiente);
        devuelta.IniciadaEnUtc.Should().BeNull();
        devuelta.ContrasenaProtegida.Should().Be(protegida);
        FicherosDe(_tenantA).Should().BeEmpty();

        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        (await LeerAsync(_tenantA, id)).Estado.Should().Be(EstadoSolicitudExportacionCompleta.Lista);
        FicherosDe(_tenantA).Should().ContainSingle();
    }

    [Fact]
    public async Task Un_apagado_al_confirmar_el_reclamo_devuelve_la_solicitud_a_pendiente()
    {
        var protector = new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider());
        var id = await SembrarAsync(_tenantA, DateTime.UtcNow, _ => { }, protector.Proteger("contrasena-de-prueba-del-reclamo"));
        using var parada = new CancellationTokenSource();
        var commits = new CommitsDelReclamo
        {
            TrasConfirmar = intento =>
            {
                if (intento != 1) return Task.CompletedTask;
                parada.Cancel();
                throw new OperationCanceledException(parada.Token);
            },
        };
        var (servicio, _) = CrearServicio(protector, interceptor: commits, conReintentos: true);

        var vuelta = () => servicio.ProcesarTenantAsync(_tenantA, parada.Token);

        await vuelta.Should().ThrowAsync<OperationCanceledException>();
        commits.Perdidos.Should().Equal(1);
        commits.Intentos.Should().Equal(EstadoSolicitudExportacionCompleta.EnCurso, EstadoSolicitudExportacionCompleta.Pendiente);
        var devuelta = await LeerAsync(_tenantA, id);
        devuelta.Estado.Should().Be(EstadoSolicitudExportacionCompleta.Pendiente);
        devuelta.ContrasenaProtegida.Should().NotBeNull();
    }

    [Fact]
    public async Task Si_otro_escribe_la_fila_tras_el_reclamo_sin_respuesta_no_se_genera_ni_se_toca()
    {
        var protector = new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider());
        var t0 = InstanteRedondo();
        var id = await SembrarAsync(_tenantA, t0, _ => { }, protector.Proteger("contrasena-de-prueba-del-reclamo"));
        // Sigue EnCurso, pero escrita por otra transacción: solo xmin la distingue del reclamo propio.
        var reescritas = 0;
        var commits = new CommitsDelReclamo
        {
            TrasConfirmar = async intento =>
            {
                if (intento != 1) return;
                await using var otro = CrearPropietario(_tenantA);
                reescritas = await otro.Database.ExecuteSqlAsync(
                    $"UPDATE \"SolicitudesExportacionCompleta\" SET \"IniciadaEnUtc\" = \"IniciadaEnUtc\" WHERE \"Id\" = {id}");
                await SinRespuesta();
            },
        };
        var (servicio, _) = CrearServicio(
            protector, new RelojAjustable(new DateTimeOffset(t0)), interceptor: commits, conReintentos: true);

        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        reescritas.Should().Be(1);
        commits.Perdidos.Should().Equal(1);
        // El segundo intento es el que la reconoce por xmin: no la tiene, así que no queda ninguna que entregar.
        commits.Intentos.Should().Equal(EstadoSolicitudExportacionCompleta.EnCurso, null);
        var ajena = await LeerAsync(_tenantA, id);
        ajena.Estado.Should().Be(EstadoSolicitudExportacionCompleta.EnCurso);
        ajena.IniciadaEnUtc.Should().Be(t0);
        FicherosDe(_tenantA).Should().BeEmpty();
    }

    // ---- El barrido de estancadas decide sobre la fila bloqueada ----

    [Fact]
    public async Task Si_el_reclamo_se_renueva_entre_la_lectura_del_barrido_y_su_guardado_no_falla_ni_pierde_la_contrasena()
    {
        var t0 = InstanteRedondo();
        var renovadaEn = t0 + GeneradorExportacionCompletaHostedService.UmbralEstancada + TimeSpan.FromSeconds(1);
        var id = await SembrarAsync(_tenantA, t0, s => s.MarcarEnCurso(t0));
        var (servicio, _) = CrearServicio(
            new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider()),
            new RelojAjustable(new DateTimeOffset(renovadaEn)));

        // La renovación está escrita y sin confirmar cuando el barrido lee: la ve todavía estancada.
        await using var otro = CrearPropietario(_tenantA);
        await using var renovacion = await otro.Database.BeginTransactionAsync();
        var solicitud = await otro.SolicitudesExportacionCompleta.SingleAsync(s => s.Id == id);
        solicitud.RenovarReclamo(renovadaEn);
        await otro.SaveChangesAsync();

        var vuelta = servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);
        (await EsperaUnBloqueoDeFilaAsync(vuelta)).Should().BeTrue("el barrido la leyó estancada y quiere bloquearla");
        await renovacion.CommitAsync();
        await vuelta;

        var enCurso = await LeerAsync(_tenantA, id);
        enCurso.Estado.Should().Be(EstadoSolicitudExportacionCompleta.EnCurso);
        enCurso.IniciadaEnUtc.Should().Be(renovadaEn);
        enCurso.ContrasenaProtegida.Should().Be("protegida");
        (await FasesAsync(_tenantA, id)).Should().NotContain(f => f.Contains(AuditoriaExportacionCompleta.FaseFallida));
    }

    // ---- Dos líderes a la vez: el estado es el token de concurrencia (ASVS 4.0.3 V1.11.3 y V11.1.6) ----

    [Fact]
    public async Task Si_el_lider_anterior_marca_Lista_antes_que_el_barrido_de_estancadas_gana_la_Lista_y_el_barrido_no_audita()
    {
        var t0 = InstanteRedondo();
        var reloj = new RelojAjustable(new DateTimeOffset(t0 + GeneradorExportacionCompletaHostedService.UmbralEstancada + TimeSpan.FromSeconds(1)));
        var id = await SembrarAsync(_tenantA, t0, s => s.MarcarEnCurso(t0));
        var ubicacion = AlmacenExportacionesCompletasEnDisco.UbicacionPara(_tenantA, id);
        var fichero = Path.Combine(_carpetaZips, ubicacion);
        Directory.CreateDirectory(Path.GetDirectoryName(fichero)!);
        await File.WriteAllTextAsync(fichero, "zip del lider anterior");
        // Antiguo: si la fila no fuera Lista, el barrido de huérfanos de la misma vuelta lo borraría.
        File.SetLastWriteTimeUtc(fichero, t0 - TimeSpan.FromHours(1));

        // El barrido del líder nuevo ya leyó la fila EnCurso; antes de que la bloquee, el anterior confirma Lista.
        var competidor = new CompiteAntesDeLaTransaccion(
            async () =>
            {
                await using var anterior = CrearRuntime();
                var solicitud = await anterior.SolicitudesExportacionCompleta.SingleAsync(s => s.Id == id);
                solicitud.MarcarLista(ubicacion, 22, t0 + TimeSpan.FromHours(3));
                anterior.RegistrosAuditoria.Add(AuditoriaExportacionCompleta.DelSistema(id, AuditoriaExportacionCompleta.FaseLista));
                await anterior.SaveChangesAsync();
            });
        var (servicio, _) = CrearServicio(new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider()), reloj, interceptor: competidor);

        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        competidor.Compitio.Should().BeTrue("la prueba solo vale si el barrido llegó a leerla como estancada");
        var lista = await LeerAsync(_tenantA, id);
        lista.Estado.Should().Be(EstadoSolicitudExportacionCompleta.Lista, "gana el primer guardado");
        lista.UbicacionFichero.Should().Be(ubicacion);
        lista.MotivoFallo.Should().BeNull();
        var fases = await FasesAsync(_tenantA, id);
        fases.Should().ContainSingle(f => f.Contains(AuditoriaExportacionCompleta.FaseLista));
        fases.Should().NotContain(f => f.Contains(AuditoriaExportacionCompleta.FaseFallida), "la transición perdedora no se audita");
        File.Exists(fichero).Should().BeTrue("el fichero de la Lista ganadora no se borra");
    }

    [Fact]
    public async Task Si_el_barrido_de_estancadas_confirma_Fallida_antes_que_la_Lista_gana_la_Fallida_y_la_Lista_no_audita()
    {
        var protector = new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider());
        var id = await SembrarAsync(_tenantA, DateTime.UtcNow, _ => { }, protector.Proteger("contrasena-de-prueba-de-la-carrera"));

        // Este proceso generó el zip y va a marcarla Lista; justo antes, el líder nuevo la da por estancada.
        var competidor = new CompiteAntesDelGuardado(
            s => s.Id == id && s.Estado == EstadoSolicitudExportacionCompleta.Lista,
            async () =>
            {
                await using var nuevo = CrearRuntime();
                var solicitud = await nuevo.SolicitudesExportacionCompleta.SingleAsync(s => s.Id == id);
                solicitud.MarcarFallida(GeneradorExportacionCompletaHostedService.MotivoEstancada, DateTime.UtcNow);
                nuevo.RegistrosAuditoria.Add(AuditoriaExportacionCompleta.DelSistema(
                    id, AuditoriaExportacionCompleta.FaseFallida, new { motivo = GeneradorExportacionCompletaHostedService.MotivoEstancada }));
                await nuevo.SaveChangesAsync();
            });
        var (servicio, _) = CrearServicio(protector, interceptor: competidor);

        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        competidor.Compitio.Should().BeTrue();
        var fallida = await LeerAsync(_tenantA, id);
        fallida.Estado.Should().Be(EstadoSolicitudExportacionCompleta.Fallida, "gana el primer guardado");
        fallida.MotivoFallo.Should().Be(GeneradorExportacionCompletaHostedService.MotivoEstancada, "ni la Lista ni un segundo fallo la sobrescriben");
        fallida.UbicacionFichero.Should().BeNull();
        var fases = await FasesAsync(_tenantA, id);
        fases.Should().NotContain(f => f.Contains(AuditoriaExportacionCompleta.FaseLista), "la transición perdedora no se audita");
        fases.Should().ContainSingle(f => f.Contains(AuditoriaExportacionCompleta.FaseFallida), "solo la del ganador");
        FicherosDe(_tenantA).Should().BeEmpty("ninguna fila nombra el zip del perdedor y se borra sin esperar al barrido de huérfanos");
    }

    [Fact]
    public async Task Si_el_guardado_de_la_Lista_se_confirma_y_despues_falla_la_Lista_y_su_fichero_se_conservan()
    {
        var protector = new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider());
        var id = await SembrarAsync(_tenantA, DateTime.UtcNow, _ => { }, protector.Proteger("contrasena-de-prueba-del-commit-ambiguo"));
        // Commit ambiguo: el guardado de Lista se confirma y la llamada falla después (p. ej. la red tras el COMMIT).
        var falla = new FallaTrasConfirmarLaLista(id);
        var (servicio, almacen) = CrearServicio(protector, interceptor: falla);

        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        falla.Fallo.Should().BeTrue("la prueba solo vale si el fallo llegó después del commit de la Lista");
        var lista = await LeerAsync(_tenantA, id);
        lista.Estado.Should().Be(EstadoSolicitudExportacionCompleta.Lista);
        lista.UbicacionFichero.Should().Be(AlmacenExportacionesCompletasEnDisco.UbicacionPara(_tenantA, id));
        (await almacen.AbrirAsync(_tenantA, lista.UbicacionFichero!)).Dispose();
        (await FasesAsync(_tenantA, id)).Should().NotContain(f => f.Contains(AuditoriaExportacionCompleta.FaseFallida),
            "FallarAsync encuentra la Lista confirmada y no la toca");
    }

    [Fact]
    public async Task Si_la_Lista_se_confirma_mientras_FallarAsync_guarda_la_Fallida_la_Lista_y_su_fichero_se_conservan()
    {
        var protector = new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider());
        var id = await SembrarAsync(_tenantA, DateTime.UtcNow, _ => { }, protector.Proteger("contrasena-de-prueba-del-conflicto-al-fallar"));
        var ubicacion = AlmacenExportacionesCompletasEnDisco.UbicacionPara(_tenantA, id);
        // El guardado de Lista falla sin confirmarse y FallarAsync lee la fila en curso; antes de que guarde la
        // Fallida, la Lista se confirma (p. ej. el COMMIT en vuelo que llega tarde). Su UPDATE choca, relee la fila
        // y la encuentra Lista con este mismo fichero: no debe borrarlo (ASVS 4.0.3 V11.1.6 y V8.3.8).
        var falla = new FallaLaListaYSeConfirmaAlFallar(id, async () =>
        {
            await using var otro = CrearRuntime();
            var solicitud = await otro.SolicitudesExportacionCompleta.SingleAsync(s => s.Id == id);
            solicitud.MarcarLista(ubicacion, 1, DateTime.UtcNow);
            await otro.SaveChangesAsync();
        });
        var (servicio, almacen) = CrearServicio(protector, interceptor: falla);

        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        falla.Fallo.Should().BeTrue("el primer guardado de Lista debe fallar sin confirmarse");
        falla.Compitio.Should().BeTrue("la prueba solo vale si la Lista se confirmó durante el guardado de la Fallida");
        var lista = await LeerAsync(_tenantA, id);
        lista.Estado.Should().Be(EstadoSolicitudExportacionCompleta.Lista, "la Fallida chocó con la Lista y no se aplicó");
        lista.UbicacionFichero.Should().Be(ubicacion);
        (await almacen.AbrirAsync(_tenantA, ubicacion)).Dispose();
        (await FasesAsync(_tenantA, id)).Should().NotContain(f => f.Contains(AuditoriaExportacionCompleta.FaseFallida),
            "la transición perdedora no se audita");
    }

    [Fact]
    public async Task Si_otro_proceso_caduca_la_anterior_mientras_se_marca_la_nueva_se_reintenta_y_la_nueva_queda_lista()
    {
        var protector = new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider());
        var reloj = new RelojAjustable(DateTimeOffset.UtcNow);
        var primera = await SembrarAsync(_tenantA, reloj.GetUtcNow().UtcDateTime, _ => { }, protector.Proteger("contrasena-de-prueba-primera"));
        var (servicio, _) = CrearServicio(protector, reloj);
        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        reloj.Avanzar(SolicitudExportacionCompleta.IntervaloMinimo + TimeSpan.FromHours(1));
        var segunda = await SembrarAsync(_tenantA, reloj.GetUtcNow().UtcDateTime, _ => { }, protector.Proteger("contrasena-de-prueba-segunda"));
        var competidor = new CompiteAntesDelGuardado(
            s => s.Id == primera && s.Estado == EstadoSolicitudExportacionCompleta.Caducada,
            async () =>
            {
                await using var otro = CrearRuntime();
                var anterior = await otro.SolicitudesExportacionCompleta.SingleAsync(s => s.Id == primera);
                anterior.CaducarPorSustitucion(reloj.GetUtcNow().UtcDateTime);
                otro.RegistrosAuditoria.Add(AuditoriaExportacionCompleta.DelSistema(primera, AuditoriaExportacionCompleta.FaseCaducada));
                await otro.SaveChangesAsync();
            });
        var (servicioQueCompite, _) = CrearServicio(protector, reloj, interceptor: competidor);

        await servicioQueCompite.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        competidor.Compitio.Should().BeTrue();
        (await LeerAsync(_tenantA, segunda)).Estado.Should().Be(EstadoSolicitudExportacionCompleta.Lista,
            "el choque fue con la anterior, no con la nueva: se reintenta y la exportación generada no se pierde");
        (await FasesAsync(_tenantA, segunda)).Should().ContainSingle(f => f.Contains(AuditoriaExportacionCompleta.FaseLista));
        (await FasesAsync(_tenantA, primera)).Count(f => f.Contains(AuditoriaExportacionCompleta.FaseCaducada))
            .Should().Be(1, "la caducidad de la anterior se audita una vez, la del proceso que ganó");
    }

    // ---- Interrupción, espacio, sustitución y huérfanos ----

    [Fact]
    public async Task Un_apagado_a_mitad_la_marca_fallida_por_interrumpida_sin_contrasena_ni_temporal()
    {
        var protector = new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider());
        var id = await SembrarAsync(_tenantA, DateTime.UtcNow, _ => { }, protector.Proteger("contrasena-de-prueba-del-apagado"));
        using var parada = new CancellationTokenSource();
        var (servicio, _) = CrearServicio(new ProtectorQueCancela(protector, parada));

        var vuelta = () => servicio.ProcesarTenantAsync(_tenantA, parada.Token);

        await vuelta.Should().ThrowAsync<OperationCanceledException>("el apagado se propaga después de marcarla");
        var fallida = await LeerAsync(_tenantA, id);
        fallida.Estado.Should().Be(EstadoSolicitudExportacionCompleta.Fallida);
        fallida.MotivoFallo.Should().Be(GeneradorExportacionCompletaHostedService.MotivoInterrumpida);
        fallida.ContrasenaProtegida.Should().BeNull();
        (await FasesAsync(_tenantA, id)).Should().ContainSingle(f =>
            f.Contains(AuditoriaExportacionCompleta.FaseFallida) && f.Contains(GeneradorExportacionCompletaHostedService.MotivoInterrumpida));
        FicherosDe(_tenantA).Should().BeEmpty("el temporal del intento interrumpido se descarta");
    }

    [Fact]
    public async Task Sin_el_espacio_libre_minimo_la_solicitud_falla_por_sin_espacio_y_no_escribe_nada()
    {
        var protector = new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider());
        var id = await SembrarAsync(_tenantA, DateTime.UtcNow, _ => { }, protector.Proteger("contrasena-de-prueba-del-espacio"));
        // Ningún volumen tiene long.MaxValue bytes libres: la medida real del volumen dice que no hay espacio.
        var (servicio, _) = CrearServicio(protector, espacioLibreMinimo: long.MaxValue);

        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        var fallida = await LeerAsync(_tenantA, id);
        fallida.Estado.Should().Be(EstadoSolicitudExportacionCompleta.Fallida);
        fallida.MotivoFallo.Should().Be(GeneradorExportacionCompletaHostedService.MotivoSinEspacio);
        fallida.ContrasenaProtegida.Should().BeNull();
        (await FasesAsync(_tenantA, id)).Should().ContainSingle(f =>
            f.Contains(AuditoriaExportacionCompleta.FaseFallida) && f.Contains(GeneradorExportacionCompletaHostedService.MotivoSinEspacio));
        FicherosDe(_tenantA).Should().BeEmpty();
    }

    [Fact]
    public void El_espacio_libre_minimo_por_defecto_es_5_GiB_y_no_admite_negativos()
    {
        new OpcionesAlmacenExportacionesCompletas().EspacioLibreMinimoBytes.Should().Be(5L * 1024 * 1024 * 1024);

        var negativo = () => new AlmacenExportacionesCompletasEnDisco(
            Options.Create(new OpcionesAlmacenExportacionesCompletas { Ruta = _carpetaZips, EspacioLibreMinimoBytes = -1 }),
            Options.Create(new DiskFileStorageServiceOptions()), new EntornoDePrueba(_carpetaZips));
        negativo.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task Al_quedar_lista_una_nueva_la_anterior_del_Tenant_caduca_por_sustitucion_y_se_borra_su_fichero()
    {
        var protector = new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider());
        var reloj = new RelojAjustable(DateTimeOffset.UtcNow);
        var primera = await SembrarAsync(_tenantA, reloj.GetUtcNow().UtcDateTime, _ => { }, protector.Proteger("contrasena-de-prueba-primera"));
        var (servicio, almacen) = CrearServicio(protector, reloj);
        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);
        var ubicacionPrimera = (await LeerAsync(_tenantA, primera)).UbicacionFichero!;

        reloj.Avanzar(SolicitudExportacionCompleta.IntervaloMinimo + TimeSpan.FromHours(1));
        var segunda = await SembrarAsync(_tenantA, reloj.GetUtcNow().UtcDateTime, _ => { }, protector.Proteger("contrasena-de-prueba-segunda"));
        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        var sustituida = await LeerAsync(_tenantA, primera);
        sustituida.Estado.Should().Be(EstadoSolicitudExportacionCompleta.Caducada);
        sustituida.UbicacionFichero.Should().BeNull();
        (await LeerAsync(_tenantA, segunda)).Estado.Should().Be(EstadoSolicitudExportacionCompleta.Lista);
        (await FasesAsync(_tenantA, primera)).Should().ContainSingle(f =>
            f.Contains(AuditoriaExportacionCompleta.FaseCaducada) && f.Contains(GeneradorExportacionCompletaHostedService.MotivoSustituida));
        var abrir = () => almacen.AbrirAsync(_tenantA, ubicacionPrimera);
        await abrir.Should().ThrowAsync<FileNotFoundException>("el fichero de la sustituida se borra");
        FicherosDe(_tenantA).Should().ContainSingle("como mucho un zip listo por Tenant");
    }

    [Fact]
    public async Task Si_el_guardado_de_la_sustitucion_falla_la_anterior_sigue_lista_y_con_su_fichero()
    {
        var protector = new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider());
        var reloj = new RelojAjustable(DateTimeOffset.UtcNow);
        var primera = await SembrarAsync(_tenantA, reloj.GetUtcNow().UtcDateTime, _ => { }, protector.Proteger("contrasena-de-prueba-primera"));
        var (servicio, almacen) = CrearServicio(protector, reloj);
        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);
        var ubicacionPrimera = (await LeerAsync(_tenantA, primera)).UbicacionFichero!;

        reloj.Avanzar(SolicitudExportacionCompleta.IntervaloMinimo + TimeSpan.FromHours(1));
        var segunda = await SembrarAsync(_tenantA, reloj.GetUtcNow().UtcDateTime, _ => { }, protector.Proteger("contrasena-de-prueba-segunda"));
        var (servicioQueFalla, _) = CrearServicio(protector, reloj, interceptor: new FallaAlGuardarUnaSustitucion());
        await servicioQueFalla.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        (await LeerAsync(_tenantA, segunda)).Estado.Should().Be(EstadoSolicitudExportacionCompleta.Fallida);
        var anterior = await LeerAsync(_tenantA, primera);
        anterior.Estado.Should().Be(EstadoSolicitudExportacionCompleta.Lista, "el guardado que la caducaba no se confirmó");
        anterior.UbicacionFichero.Should().Be(ubicacionPrimera);
        (await almacen.AbrirAsync(_tenantA, ubicacionPrimera)).Dispose();
        FicherosDe(_tenantA).Should().ContainSingle("el zip de la fallida se borra y el de la anterior se conserva");
    }

    [Fact]
    public async Task El_barrido_de_cada_Tenant_propietario_solo_caduca_sus_solicitudes_y_limpia_su_carpeta()
    {
        var protector = new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider());
        var reloj = new RelojAjustable(DateTimeOffset.UtcNow);
        var (servicio, _) = CrearServicio(protector, reloj);
        var temporal = $"{Guid.NewGuid():N}.zip.tmp-{Guid.NewGuid():N}";
        var huerfano = $"{Guid.NewGuid():N}.zip";

        async Task<(SolicitudExportacionCompleta Solicitud, string Zip, string Temporal, string Huerfano)> PrepararAsync(Guid tenant)
        {
            var id = await SembrarAsync(tenant, reloj.GetUtcNow().UtcDateTime, _ => { },
                protector.Proteger("contrasena-de-prueba-de-limpieza"));
            await servicio.ProcesarTenantAsync(tenant, CancellationToken.None);
            var solicitud = await LeerAsync(tenant, id);
            solicitud.Estado.Should().Be(EstadoSolicitudExportacionCompleta.Lista);
            solicitud.UbicacionFichero.Should().Be(AlmacenExportacionesCompletasEnDisco.UbicacionPara(tenant, id));
            var zip = Path.Combine(_carpetaZips, solicitud.UbicacionFichero!);
            File.Exists(zip).Should().BeTrue();
            var carpeta = Path.Combine(_carpetaZips, tenant.ToString("N"));
            var tmp = Path.Combine(carpeta, temporal);
            var sinSolicitud = Path.Combine(carpeta, huerfano);
            foreach (var ruta in new[] { tmp, sinSolicitud })
            {
                await File.WriteAllTextAsync(ruta, tenant.ToString("N"));
                File.SetLastWriteTimeUtc(ruta, reloj.GetUtcNow().UtcDateTime
                    - GeneradorExportacionCompletaHostedService.UmbralEstancada - TimeSpan.FromHours(1));
            }
            return (solicitud, zip, tmp, sinSolicitud);
        }

        var a = await PrepararAsync(_tenantA);
        var b = await PrepararAsync(_tenantB);
        foreach (var ruta in new[] { a.Zip, a.Temporal, a.Huerfano })
            File.Exists(ruta).Should().BeTrue("el barrido inicial del segundo Tenant propietario conserva {0}", ruta);
        var contenidoB = await File.ReadAllBytesAsync(b.Zip);
        contenidoB.Should().NotBeEmpty();
        reloj.Avanzar(SolicitudExportacionCompleta.Vigencia + TimeSpan.FromMinutes(1));
        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        var caducada = await LeerAsync(_tenantA, a.Solicitud.Id);
        caducada.Estado.Should().Be(EstadoSolicitudExportacionCompleta.Caducada);
        caducada.UbicacionFichero.Should().BeNull();
        foreach (var ruta in new[] { a.Zip, a.Temporal, a.Huerfano })
            File.Exists(ruta).Should().BeFalse("el barrido ya procesó {0}", ruta);

        var conservada = await LeerAsync(_tenantB, b.Solicitud.Id);
        conservada.Estado.Should().Be(EstadoSolicitudExportacionCompleta.Lista);
        conservada.UbicacionFichero.Should().Be(b.Solicitud.UbicacionFichero);
        (await File.ReadAllBytesAsync(b.Zip)).Should().Equal(contenidoB);
        foreach (var ruta in new[] { b.Temporal, b.Huerfano })
            (await File.ReadAllTextAsync(ruta)).Should().Be(_tenantB.ToString("N"));
    }

    [Fact]
    public async Task El_barrido_borra_temporales_y_zips_huerfanos_antiguos_y_conserva_el_de_la_lista_y_lo_reciente()
    {
        var protector = new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider());
        var id = await SembrarAsync(_tenantA, DateTime.UtcNow, _ => { }, protector.Proteger("contrasena-de-prueba-de-huerfanos"));
        var (servicio, _) = CrearServicio(protector);
        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        var carpeta = Path.Combine(_carpetaZips, _tenantA.ToString("N"));
        var deLaLista = Path.Combine(_carpetaZips, (await LeerAsync(_tenantA, id)).UbicacionFichero!);
        var temporalViejo = Path.Combine(carpeta, $"{Guid.NewGuid():N}.zip.tmp-{Guid.NewGuid():N}");
        var zipHuerfano = Path.Combine(carpeta, $"{Guid.NewGuid():N}.zip");
        var temporalReciente = Path.Combine(carpeta, $"{Guid.NewGuid():N}.zip.tmp-{Guid.NewGuid():N}");
        var ajeno = Path.Combine(carpeta, "otro-fichero.txt");
        // Una en curso cuyo zip ya se renombró pero todavía no se marcó Lista: su ubicación es la de su Id.
        var enCurso = await SembrarAsync(_tenantA, DateTime.UtcNow, s => s.MarcarEnCurso(DateTime.UtcNow));
        var deLaEnCurso = Path.Combine(_carpetaZips, AlmacenExportacionesCompletasEnDisco.UbicacionPara(_tenantA, enCurso));
        foreach (var ruta in new[] { temporalViejo, zipHuerfano, temporalReciente, ajeno, deLaEnCurso })
            await File.WriteAllTextAsync(ruta, "x");
        var antiguo = DateTime.UtcNow - GeneradorExportacionCompletaHostedService.UmbralEstancada - TimeSpan.FromHours(1);
        foreach (var ruta in new[] { temporalViejo, zipHuerfano, deLaLista, ajeno, deLaEnCurso })
            File.SetLastWriteTimeUtc(ruta, antiguo);

        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        File.Exists(temporalViejo).Should().BeFalse();
        File.Exists(zipHuerfano).Should().BeFalse("ninguna solicitud lista o viva lo nombra");
        File.Exists(deLaLista).Should().BeTrue("es el de la exportación lista, aunque sea antiguo");
        File.Exists(deLaEnCurso).Should().BeTrue("es el de una solicitud viva que aún no se marcó Lista");
        File.Exists(temporalReciente).Should().BeTrue("puede ser el de una generación en marcha");
        File.Exists(ajeno).Should().BeTrue("solo se borran ficheros de nombre conocido");
    }

    // ---- Descarga contra PostgreSQL ----

    [Fact]
    public async Task La_lectura_ve_el_zip_generado_y_la_descarga_rechaza_el_fichero_truncado_sin_auditar()
    {
        var protector = new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider());
        var reloj = new RelojAjustable(new DateTimeOffset(InstanteRedondo()));
        var id = await SembrarAsync(_tenantA, reloj.GetUtcNow().UtcDateTime, _ => { }, protector.Proteger("contrasena-de-prueba-de-longitud"));
        var (servicio, almacen) = CrearServicio(protector, reloj);
        using var ambito = AmbitoTenantExplicito.Establecer(_tenantA);
        await using var contexto = CrearRuntime();
        var pendiente = await contexto.SolicitudesExportacionCompleta.SingleAsync(s => s.Id == id);
        pendiente.Estado.Should().Be(EstadoSolicitudExportacionCompleta.Pendiente);

        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);
        var repositorio = new SolicitudExportacionCompletaRepository(contexto);
        (await repositorio.ListarActualesAsync()).Should().ContainSingle().Which.Estado.Should().Be(EstadoSolicitudExportacionCompleta.Lista);
        await File.WriteAllBytesAsync(FicherosDe(_tenantA).Single(), new byte[1]);

        var resultado = await Descarga(contexto, _tenantA, almacen, reloj)
            .Handle(new DescargarExportacionCompletaCommand(id), CancellationToken.None);
        resultado.Error.Should().Be(ErroresDescargaExportacionCompleta.NoDisponible);
        (await FasesAsync(_tenantA, id)).Should().NotContain(f => f.Contains(AuditoriaExportacionCompleta.FaseDescargada));
    }

    [Fact]
    public async Task Si_falla_la_lectura_tras_autorizar_se_conservan_las_dos_evidencias_del_intento()
    {
        var protector = new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider());
        var reloj = new RelojAjustable(new DateTimeOffset(InstanteRedondo()));
        var id = await SembrarAsync(_tenantA, reloj.GetUtcNow().UtcDateTime, _ => { }, protector.Proteger("prueba-transferencia"));
        var (servicio, almacen) = CrearServicio(protector, reloj);
        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        using (AmbitoTenantExplicito.Establecer(_tenantA))
        {
            await using var runtime = CrearRuntime();
            var descarga = await Descarga(runtime, _tenantA, new AlmacenConLecturaFallida(almacen), reloj)
                .Handle(new DescargarExportacionCompletaCommand(id), CancellationToken.None);
            await using var flujo = descarga.Valor.Contenido;
            var intento = () => descarga.Valor.TransferirAsync(async () =>
            {
                var buffer = new byte[1];
                await flujo.ReadExactlyAsync(buffer);
                await flujo.ReadExactlyAsync(buffer);
                return true;
            });
            await intento.Should().ThrowAsync<IOException>();
        }

        var fases = await FasesAsync(_tenantA, id);
        var autorizacion = fases.Single(f => f.Contains("FlujoAutorizado"));
        using var json = System.Text.Json.JsonDocument.Parse(autorizacion);
        var intentoId = json.RootElement.GetProperty("datos").GetProperty("intentoId").GetGuid();
        fases.Single(f => f.Contains(AuditoriaExportacionCompleta.FaseTransferencia))
            .Should().Contain(intentoId.ToString()).And.Contain("Fallida").And.NotContain("EnlaceOfrecido");
    }

    private sealed class AlmacenConLecturaFallida(IAlmacenExportacionesCompletas almacen) : IAlmacenExportacionesCompletas
    {
        public async Task<Stream> AbrirAsync(Guid tenantId, string ubicacion, CancellationToken cancellationToken = default)
        {
            await using var original = await almacen.AbrirAsync(tenantId, ubicacion, cancellationToken);
            return new LecturaFallida(new byte[checked((int)original.Length)]);
        }
    }

    private sealed class LecturaFallida(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position == 0 ? base.ReadAsync(buffer, cancellationToken) : ValueTask.FromException<int>(new IOException());
    }

    [Fact]
    public async Task La_descarga_entrega_el_zip_del_Tenant_audita_y_deja_de_entregarlo_al_caducar()
    {
        var protector = new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider());
        const string contrasena = "contrasena-de-prueba-de-la-descarga";
        // Sin fracción de segundo: CaducaEnUtc vuelve de PostgreSQL sin truncar y el borde exacto se compara bien.
        var reloj = new RelojAjustable(new DateTimeOffset(InstanteRedondo()));
        var id = await SembrarAsync(_tenantA, reloj.GetUtcNow().UtcDateTime, _ => { }, protector.Proteger(contrasena));
        var (servicio, almacen) = CrearServicio(protector, reloj);
        await servicio.ProcesarTenantAsync(_tenantA, CancellationToken.None);

        using (AmbitoTenantExplicito.Establecer(_tenantA))
        {
            await using var runtimeA = CrearRuntime();
            var resultado = await Descarga(runtimeA, _tenantA, almacen, reloj)
                .Handle(new DescargarExportacionCompletaCommand(id), CancellationToken.None);

            resultado.EsExitoso.Should().BeTrue();
            await using (var contenido = resultado.Valor.Contenido)
            {
                using var zip = new ZipFile(contenido, leaveOpen: false) { Password = contrasena };
                zip.Count.Should().BeGreaterThan(0);
            }
            resultado.Valor.TamanoBytes.Should().BeGreaterThan(0);
        }
        (await FasesAsync(_tenantA, id)).Should().ContainSingle(f => f.Contains(AuditoriaExportacionCompleta.FaseDescargada));

        using (AmbitoTenantExplicito.Establecer(_tenantB))
        {
            await using var runtimeB = CrearRuntime();
            (await Descarga(runtimeB, _tenantB, almacen, reloj).Handle(new DescargarExportacionCompletaCommand(id), CancellationToken.None))
                .Error.Codigo.Should().Be(ErroresDescargaExportacionCompleta.NoDisponible.Codigo, "RLS oculta la de otro Tenant");
        }

        reloj.Avanzar(SolicitudExportacionCompleta.Vigencia);
        using (AmbitoTenantExplicito.Establecer(_tenantA))
        {
            await using var runtimeA = CrearRuntime();
            (await Descarga(runtimeA, _tenantA, almacen, reloj).Handle(new DescargarExportacionCompletaCommand(id), CancellationToken.None))
                .Error.Codigo.Should().Be(ErroresDescargaExportacionCompleta.NoDisponible.Codigo, "caduca en el instante exacto de su vigencia");
        }
        (await FasesAsync(_tenantA, id)).Count(f => f.Contains(AuditoriaExportacionCompleta.FaseDescargada))
            .Should().Be(1, "una descarga rechazada no se audita como entregada");
    }

    private static DescargarExportacionCompletaCommandHandler Descarga(
        CaeManagerDbContext contexto, Guid tenantId, IAlmacenExportacionesCompletas almacen, TimeProvider reloj)
    {
        var usuarioId = Guid.NewGuid();
        return new DescargarExportacionCompletaCommandHandler(
            new CurrentUserServiceFalso(usuarioId, "Administrador", tenantId), new TenantActualPorAmbito(),
            new ActorFijo(ActorAuditoria.Normal(usuarioId)), new SinSesionPrivilegiada(), new AdministradorEnBase(),
            contexto, new SolicitudExportacionCompletaRepository(contexto), almacen, contexto, reloj, new PuertaAccesoDatos());
    }

    /// <summary>Un instante sin fracción de segundo: PostgreSQL guarda microsegundos y los bordes se comparan exactos.</summary>
    private static DateTime InstanteRedondo()
    {
        var ahora = DateTime.UtcNow;
        return new DateTime(ahora.Ticks - ahora.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
    }

    /// <summary>Siembra una solicitud bajo runtime y el Tenant explícito, en el estado que deje <paramref name="preparar"/>.</summary>
    private async Task<Guid> SembrarAsync(
        Guid tenantId, DateTime solicitadaEnUtc, Action<SolicitudExportacionCompleta> preparar, string contrasenaProtegida = "protegida")
    {
        using var _ = AmbitoTenantExplicito.Establecer(tenantId);
        await using var runtime = CrearRuntime();
        var solicitud = new SolicitudExportacionCompleta(_administradorId, contrasenaProtegida, solicitadaEnUtc);
        preparar(solicitud);
        runtime.SolicitudesExportacionCompleta.Add(solicitud);
        await runtime.SaveChangesAsync();
        return solicitud.Id;
    }

    private async Task<SolicitudExportacionCompleta> LeerAsync(Guid tenantId, Guid id)
    {
        using var _ = AmbitoTenantExplicito.Establecer(tenantId);
        await using var runtime = CrearRuntime();
        return await runtime.SolicitudesExportacionCompleta.AsNoTracking().SingleAsync(s => s.Id == id);
    }

    private async Task<List<string>> FasesAsync(Guid tenantId, Guid id)
    {
        using var _ = AmbitoTenantExplicito.Establecer(tenantId);
        await using var runtime = CrearRuntime();
        return await runtime.RegistrosAuditoria.AsNoTracking()
            .Where(r => r.EntidadTipo == AuditoriaExportacionCompleta.EntidadTipo && r.EntidadId == id)
            .Select(r => r.DatosDespues!).ToListAsync();
    }

    private string[] FicherosDe(Guid tenantId)
    {
        var carpeta = Path.Combine(_carpetaZips, tenantId.ToString("N"));
        return Directory.Exists(carpeta) ? Directory.GetFiles(carpeta) : [];
    }

    /// <summary>Si alguna sesión de esta base espera a otra (un bloqueo de fila) antes de que la operación termine.</summary>
    private async Task<bool> EsperaUnBloqueoDeFilaAsync(Task operacion)
    {
        await using var lectura = CrearPropietario(null);
        for (var intento = 0; intento < 300 && !operacion.IsCompleted; intento++)
        {
            var esperando = await lectura.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value"
                FROM pg_stat_activity a
                WHERE a.datname = current_database() AND cardinality(pg_blocking_pids(a.pid)) > 0
                """).SingleAsync();
            if (esperando >= 1) return true;
            await Task.Delay(100);
        }
        return false;
    }

    private (GeneradorExportacionCompletaHostedService, AlmacenExportacionesCompletasEnDisco) CrearServicio(
        IProtectorContrasenaExportacion protector, TimeProvider? reloj = null, long espacioLibreMinimo = 1,
        Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? interceptor = null, bool conReintentos = false)
    {
        // Mínimo de 1 byte por defecto: la comprobación de espacio mide el volumen real sin depender de cuánto
        // disco tenga el ejecutor de CI.
        var almacen = new AlmacenExportacionesCompletasEnDisco(
            Options.Create(new OpcionesAlmacenExportacionesCompletas { Ruta = _carpetaZips, EspacioLibreMinimoBytes = espacioLibreMinimo }),
            Options.Create(new DiskFileStorageServiceOptions()),
            new EntornoDePrueba(_carpetaZips));
        var servicios = new ServiceCollection()
            .AddScoped(_ => CrearRuntimeCon(conReintentos, interceptor is null ? [] : [interceptor]))
            .AddScoped<ITenantsQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>())
            .AddSingleton(almacen)
            .AddSingleton<IFileStorageService, AlmacenSinDocumentos>()
            .AddSingleton(protector)
            .BuildServiceProvider();
        return (new GeneradorExportacionCompletaHostedService(
            servicios.GetRequiredService<IServiceScopeFactory>(), new SinEleccion(), reloj ?? TimeProvider.System,
            NullLogger<GeneradorExportacionCompletaHostedService>.Instance), almacen);
    }

    private static SolicitarExportacionCompletaCommandHandler Solicitud(CaeManagerDbContext contexto, Guid tenantId)
    {
        var usuarioId = Guid.NewGuid();
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        return new SolicitarExportacionCompletaCommandHandler(
            new CurrentUserServiceFalso(usuarioId, "Administrador", tenantId), tenant,
            new ActorFijo(ActorAuditoria.Normal(usuarioId)), new SinSesionPrivilegiada(), new AdministradorEnBase(),
            contexto, new CandadoExportacionCompleta(contexto, new TransaccionDeComando(contexto), tenant),
            new SolicitudExportacionCompletaRepository(contexto),
            new ProtectorContrasenaExportacion(new EphemeralDataProtectionProvider()), contexto, TimeProvider.System);
    }

    private static async Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction> TomarCandadoAsync(
        CaeManagerDbContext contexto, Guid tenantId)
    {
        var transaccion = await contexto.Database.BeginTransactionAsync();
        var clave = CandadoExportacionCompleta.Espacio + tenantId;
        await contexto.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({clave}, 0))");
        return transaccion;
    }

    private async Task<bool> EsperanElCandadoAsync(Guid tenantId, int esperados, params Task[] operaciones)
    {
        var clave = CandadoExportacionCompleta.Espacio + tenantId;
        await using var lectura = CrearPropietario(tenantId);
        for (var intento = 0; intento < 300 && !operaciones.Any(o => o.IsCompleted); intento++)
        {
            var esperando = await lectura.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value"
                FROM pg_locks l
                JOIN pg_database d ON d.oid = l.database
                WHERE l.locktype = 'advisory' AND NOT l.granted AND d.datname = current_database()
                  AND ((l.classid::bigint << 32) | l.objid::bigint) = hashtextextended({clave}, 0)
                """).SingleAsync();
            if (esperando >= esperados) return true;
            await Task.Delay(100);
        }
        return false;
    }

    /// <summary>Como propietario de la base: siembra y candado, que no son lo que se mide.</summary>
    private CaeManagerDbContext CrearPropietario(Guid? tenantId)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenantActual);
    }

    /// <summary>Como el servicio de fondo: <c>cae_app_runtime</c>, sin usuario; el Tenant sale del ámbito explícito.</summary>
    private CaeManagerDbContext CrearRuntime(params Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] adicionales) =>
        CrearRuntimeCon(conReintentos: false, adicionales);

    /// <param name="conReintentos">Con la estrategia de ejecución de ConfiguracionDeContexto, que repite tras un fallo transitorio.</param>
    private CaeManagerDbContext CrearRuntimeCon(bool conReintentos, Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] adicionales)
    {
        var tenant = new TenantActualPorAmbito();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion), npgsql =>
            {
                if (conReintentos)
                    npgsql.EnableRetryOnFailure();
            })
            .AddInterceptors(
                new TenantSelladoInterceptor(tenant),
                new TenantRlsConnectionInterceptor(tenant, new SinClienteActivo(), new CurrentUserServiceFalso(), BaseDatosPostgresDePruebas.FirmanteContextoRls))
            .AddInterceptors(adicionales)
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class TenantActualPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }

    private sealed class SinClienteActivo : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class SinSesionPrivilegiada : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);
        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);
    }

    private sealed class AdministradorEnBase : IAdministradorDelTenantPropietario
    {
        public Task<bool> EsAdministradorEnBaseAsync(Guid usuarioId, Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class SinEleccion : IEleccionLiderService
    {
        public Task<bool> IntentarEjecutarComoLiderAsync(string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken) =>
            throw new NotSupportedException("La prueba llama a ProcesarTenantAsync directamente.");
    }

    private sealed class AlmacenSinDocumentos : IFileStorageService
    {
        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new FileNotFoundException(identificador);
        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private static Task SinRespuesta() => throw new TimeoutException("Respuesta del COMMIT perdida después de confirmar.");

    /// <summary>
    /// Apunta los COMMIT del contexto que reclama, que es el primero que confirma en la vuelta, y deja provocar fallos en
    /// ellos. De cada intento guarda en qué estado dejaba la solicitud, o <c>null</c> si no tenía ninguna.
    /// </summary>
    private sealed class CommitsDelReclamo : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        private Guid? _contexto;

        public List<EstadoSolicitudExportacionCompleta?> Intentos { get; } = [];
        /// <summary>Los intentos cuyo COMMIT se guardó y acabó en excepción, contados desde 1.</summary>
        public List<int> Perdidos { get; } = [];
        public Action<int> AntesDeConfirmar { get; init; } = _ => { };
        public Func<int, Task> TrasConfirmar { get; init; } = _ => Task.CompletedTask;

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult> TransactionCommittingAsync(
            System.Data.Common.DbTransaction transaction,
            Microsoft.EntityFrameworkCore.Diagnostics.TransactionEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            var contexto = eventData.Context!.ContextId.InstanceId;
            if ((_contexto ??= contexto) == contexto)
            {
                Intentos.Add(eventData.Context.ChangeTracker.Entries<SolicitudExportacionCompleta>().SingleOrDefault()?.Entity.Estado);
                AntesDeConfirmar(Intentos.Count);
            }
            return ValueTask.FromResult(result);
        }

        public override async Task TransactionCommittedAsync(
            System.Data.Common.DbTransaction transaction,
            Microsoft.EntityFrameworkCore.Diagnostics.TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ContextId.InstanceId != _contexto) return;
            var intento = Intentos.Count;
            try
            {
                await TrasConfirmar(intento);
            }
            catch
            {
                Perdidos.Add(intento);
                throw;
            }
        }
    }

    /// <summary>
    /// Deja que otro escriba justo antes de la primera transacción del servicio: en el barrido, entre la lectura de las
    /// candidatas y el bloqueo de la fila.
    /// </summary>
    private sealed class CompiteAntesDeLaTransaccion(Func<Task> competidor)
        : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        public bool Compitio { get; private set; }

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbTransaction>> TransactionStartingAsync(
            System.Data.Common.DbConnection connection,
            Microsoft.EntityFrameworkCore.Diagnostics.TransactionStartingEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (!Compitio)
            {
                Compitio = true;
                await competidor();
            }
            return result;
        }
    }

    /// <summary>Hace fallar el guardado que caduca una exportación lista por sustitución, antes de confirmarlo.</summary>
    private sealed class FallaAlGuardarUnaSustitucion : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<SolicitudExportacionCompleta>().Any(e =>
                    e.State == EntityState.Modified && e.Entity.Estado == EstadoSolicitudExportacionCompleta.Caducada))
                throw new DbUpdateException("Fallo simulado del guardado de la sustitución.");
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    /// <summary>
    /// Intercala el guardado de otro proceso: la primera vez que el servicio va a guardar una solicitud modificada que
    /// cumple <paramref name="cuando"/>, ejecuta antes <paramref name="competidor"/> en su propio contexto y conexión.
    /// </summary>
    private sealed class CompiteAntesDelGuardado(Func<SolicitudExportacionCompleta, bool> cuando, Func<Task> competidor)
        : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public bool Compitio { get; private set; }

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!Compitio && eventData.Context!.ChangeTracker.Entries<SolicitudExportacionCompleta>()
                    .Any(e => e.State == EntityState.Modified && cuando(e.Entity)))
            {
                Compitio = true;
                await competidor();
            }
            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    /// <summary>Lanza después del commit del primer guardado que deja Lista la solicitud <paramref name="id"/>.</summary>
    private sealed class FallaTrasConfirmarLaLista(Guid id) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public bool Fallo { get; private set; }

        public override async ValueTask<int> SavedChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            var guardado = await base.SavedChangesAsync(eventData, result, cancellationToken);
            if (!Fallo && eventData.Context!.ChangeTracker.Entries<SolicitudExportacionCompleta>()
                    .Any(e => e.Entity.Id == id && e.Entity.Estado == EstadoSolicitudExportacionCompleta.Lista))
            {
                Fallo = true;
                throw new InvalidOperationException("Fallo simulado después del commit de la Lista.");
            }
            return guardado;
        }
    }

    /// <summary>
    /// Hace fallar, antes de confirmarlo, el primer guardado que deja Lista la solicitud <paramref name="id"/>, y
    /// cuando después se va a guardar su Fallida, ejecuta antes <paramref name="confirmarLista"/> en otro contexto.
    /// </summary>
    private sealed class FallaLaListaYSeConfirmaAlFallar(Guid id, Func<Task> confirmarLista)
        : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public bool Fallo { get; private set; }
        public bool Compitio { get; private set; }

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var propia = eventData.Context!.ChangeTracker.Entries<SolicitudExportacionCompleta>()
                .Where(e => e.State == EntityState.Modified && e.Entity.Id == id).Select(e => e.Entity).SingleOrDefault();
            if (!Fallo && propia?.Estado == EstadoSolicitudExportacionCompleta.Lista)
            {
                Fallo = true;
                throw new InvalidOperationException("Fallo simulado del guardado de la Lista, antes del commit.");
            }
            if (Fallo && !Compitio && propia?.Estado == EstadoSolicitudExportacionCompleta.Fallida)
            {
                Compitio = true;
                await confirmarLista();
            }
            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    /// <summary>Simula el apagado justo después de reclamar: pide la parada al leer la contraseña.</summary>
    private sealed class ProtectorQueCancela(IProtectorContrasenaExportacion interno, CancellationTokenSource parada)
        : IProtectorContrasenaExportacion
    {
        public string Proteger(string contrasena) => interno.Proteger(contrasena);

        public string Desproteger(string contrasenaProtegida)
        {
            parada.Cancel();
            return interno.Desproteger(contrasenaProtegida);
        }
    }

    private sealed class EntornoDePrueba(string ruta) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "CaeManager.IntegrationTests";
        public string ContentRootPath { get; set; } = ruta;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class RelojAjustable(DateTimeOffset inicio) : TimeProvider
    {
        private DateTimeOffset _ahora = inicio;
        public void Avanzar(TimeSpan intervalo) => _ahora += intervalo;
        public override DateTimeOffset GetUtcNow() => _ahora;
    }
}
