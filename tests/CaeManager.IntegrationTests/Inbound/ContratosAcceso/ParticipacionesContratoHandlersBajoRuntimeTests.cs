using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnadirParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnularParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RetirarParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.IntegrationTests.Operaciones;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

public partial class ContratosAccesoBajoRuntimeTests
{
    [Fact]
    public async Task Cancelar_el_cambio_de_vigencia_interrumpe_la_espera_sin_cerrar_porteria()
    {
        await using var porteria = Contexto(_propietario.Id, _administrador);
        var centro = await porteria.ContratosAcceso.Where(c => c.Id == _contratoVigente).Select(c => c.CentroId).SingleAsync();
        await using var entrada = await porteria.Database.BeginTransactionAsync();
        await new RegistroAccesoRepository(porteria).BloquearVigenciaDelCentroAsync(centro);
        var pid = ((NpgsqlConnection)porteria.Database.GetDbConnection()).ProcessID;
        await using var gestion = Contexto(_propietario.Id, _administrador);
        await using var tx = await gestion.Database.BeginTransactionAsync();
        using var plazo = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var espera = new ContratoAccesoRepository(gestion).BloquearVigenciaDelCentroAsync(centro, plazo.Token);
        await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, espera, "la entrada mantiene el bloqueo compartido");
        await plazo.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => espera.WaitAsync(TimeSpan.FromSeconds(10)));
        await tx.RollbackAsync();
        await entrada.CommitAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cambiar_la_participacion_espera_a_porteria_y_relee_la_version(bool anular)
    {
        var hoy = DiaDeNegocio.Hoy();
        var tenant = new TenantActualAmbiental { TenantId = _propietario.Id };
        var actor = new CurrentUserServiceFalso(_administrador, Roles.Administrador, _propietario.Id, papel: PapelActivo.TenantDeOrigen);
        await using var db = ContextoAuditado(tenant, actor, _administrador);
        var repositorio = new ContratoAccesoRepository(db);
        var contrato = (await repositorio.ObtenerConParticipacionesPorIdAsync(_contratoVigente))!;
        var id = contrato.AnadirParticipacion(_segundaContratista, hoy.AddDays(anular ? 1 : -1)).Id;
        await db.SaveChangesAsync();
        var alcance = new AlcanceDatosService(db, actor, tenant, new SesionPrivilegiadaAusente());
        var permiso = new AutorizacionInbound(actor);

        await using var porteria = Contexto(_propietario.Id, _administrador);
        await using var tx = await porteria.Database.BeginTransactionAsync();
        await new RegistroAccesoRepository(porteria).BloquearVigenciaDelCentroAsync(contrato.CentroId);
        var pid = ((NpgsqlConnection)porteria.Database.GetDbConnection()).ProcessID;
        using var plazo = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var cambio = anular
            ? new AnularParticipacionContratoAccesoCommandHandler(repositorio, alcance, db, actor, tenant, TimeProvider.System, permiso,
                  new TransaccionDeComando(db), alcance, db)
                .Handle(new(contrato.Id, id, contrato.Version), plazo.Token)
            : new RetirarParticipacionContratoAccesoCommandHandler(repositorio, alcance, db, actor, tenant, TimeProvider.System, permiso,
                  new TransaccionDeComando(db), alcance, db)
                .Handle(new(contrato.Id, id, hoy, contrato.Version), plazo.Token);
        Result resultado;
        try
        {
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, cambio, "la transición espera a la entrada en curso");
            await using var edicion = Contexto(_propietario.Id, _administrador);
            var actual = await edicion.ContratosAcceso.SingleAsync(c => c.Id == contrato.Id);
            actual.Renovar(hoy.AddDays(40), _administrador, DateTime.UtcNow);
            await edicion.SaveChangesAsync();
        }
        finally
        {
            await tx.CommitAsync();
            resultado = await cambio;
        }
        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await db.ParticipacionesContratoAcceso.AsNoTracking().SingleAsync(p => p.Id == id)).EstaActiva.Should().BeTrue();
    }

    [Fact]
    public async Task La_cadena_se_conserva_y_la_base_rechaza_reducir_el_limite_con_una_Participacion_dependiente()
    {
        var propia = new TenantActualAmbiental { TenantId = _propietario.Id };
        var usuario = new CurrentUserServiceFalso(_administrador, Roles.Administrador, _propietario.Id, papel: PapelActivo.TenantDeOrigen);
        Guid padre;
        Guid hija;
        await using (var db = ContextoAuditado(propia, usuario, _administrador))
        {
            var contrato = await db.ContratosAcceso.AsNoTracking().Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoVigente);
            padre = contrato.Participaciones.Single().Id;
            var alcance = new AlcanceDatosService(db, usuario, propia, new SesionPrivilegiadaAusente());
            var alta = new AnadirParticipacionContratoAccesoCommandHandler(
                new ContratoAccesoRepository(db), db, db, alcance, usuario, propia, db, new AutorizacionInbound(usuario), TimeProvider.System);
            var resultado = await alta.Handle(new(contrato.Id, _segundaContratista, _diaDeSiembra,
                contrato.Version, ParticipacionPadreId: padre), default);
            resultado.EsExitoso.Should().BeTrue();
            hija = resultado.Valor;
        }
        await using (var sesion = Contexto(_propietario.Id, _administrador))
        {
            // Una escritura que omitió cargar las Participaciones también debe quedar protegida.
            var incompleto = await sesion.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
            incompleto.FijarCondiciones(new(null, null, 0, null, null, null));
            var fallo = await FluentActions.Awaiting(() => sesion.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
            fallo.Which.InnerException.Should().BeOfType<PostgresException>().Which.ConstraintName.Should().Be("CK_Participacion_Cadena");
        }
        await using var control = Contexto(_propietario.Id, _administrador);
        var actual = await control.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoVigente);
        actual.NivelMaxSubcontrata.Should().BeNull();
        actual.Participaciones.Single(p => p.Id == hija).ParticipacionPadreId.Should().Be(padre);
        await using var ajeno = Contexto(_ajeno.Id, _administradorAjeno);
        (await ajeno.Set<ParticipacionContratoAcceso>().IgnoreQueryFilters().AnyAsync(p => p.Id == hija)).Should().BeFalse();
    }

    [Fact]
    public async Task Dos_altas_sin_actualizar_la_version_del_contrato_no_comparten_la_ultima_plaza()
    {
        await using (var inicial = Contexto(_propietario.Id, _administrador))
        {
            var contrato = await inicial.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoVigente);
            contrato.FijarCondiciones(new(null, null, null, null, 1, "Una Empresa subcontratada"));
            await inicial.SaveChangesAsync();
        }
        async Task<ParticipacionContratoAcceso> Preparar(CaeManagerDbContext db, Guid empresa)
        {
            var copia = await db.ContratosAcceso.AsNoTracking().Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoVigente);
            return copia.AnadirParticipacion(empresa, _diaDeSiembra, participacionPadreId: copia.Participaciones.Single().Id);
        }
        async Task<bool> Guardar(CaeManagerDbContext db)
        {
            try
            {
                await db.SaveChangesAsync();
                return true;
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { ConstraintName: "CK_Participacion_Cadena" })
            {
                return false;
            }
        }
        await using var uno = Contexto(_propietario.Id, _administrador);
        await using var dos = Contexto(_propietario.Id, _administrador);
        uno.Add(await Preparar(uno, _segundaContratista));
        dos.Add(await Preparar(dos, _otroCliente));
        var altas = await Task.WhenAll(Guardar(uno), Guardar(dos));
        altas.Should().BeEquivalentTo([true, false]);
        await using var lectura = Contexto(_propietario.Id, _administrador);
        (await lectura.Set<ParticipacionContratoAcceso>().CountAsync(p =>
            p.ContratoAccesoId == _contratoVigente && p.ParticipacionPadreId != null)).Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_la_participacion_ya_empezo_segun_la_base_anular_o_retirar_antes_del_alta_devuelve_transicion_no_permitida(bool anular)
    {
        var tenant = new TenantActualAmbiental { TenantId = _propietario.Id };
        var usuario = new CurrentUserServiceFalso(_administrador, Roles.Administrador, _propietario.Id, papel: PapelActivo.TenantDeOrigen);
        await using var db = ContextoAuditado(tenant, usuario, _administrador);
        (await db.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
        var hoy = await db.Database.SqlQueryRaw<DateOnly>("SELECT (now() AT TIME ZONE 'Europe/Madrid')::date AS \"Value\"").SingleAsync();
        var repositorio = new ContratoAccesoRepository(db);
        var contrato = (await repositorio.ObtenerConParticipacionesPorIdAsync(_contratoVigente))!;
        var id = contrato.AnadirParticipacion(_segundaContratista, hoy).Id;
        await db.SaveChangesAsync();
        var version = contrato.Version;
        var trazas = await db.RegistrosAuditoria.CountAsync();
        db.ChangeTracker.Clear();

        // Ayer al mediodía el dominio acepta las dos vías de anulación. Solo la base ve el alta ya iniciada.
        var ayer = hoy.AddDays(-1);
        var reloj = new RelojParticipaciones(new DateTimeOffset(ayer.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero));
        var ambito = new AlcanceDatosService(db, usuario, tenant, new SesionPrivilegiadaAusente());
        var permiso = new AutorizacionInbound(usuario);
        PostgresException? rechazo = null;
        db.SaveChangesFailed += (_, fallo) => rechazo = fallo.Exception.InnerException as PostgresException;
        var resultado = anular
            ? await EscrituraConFechaContrato.EjecutarAsync(db,
                new AnularParticipacionContratoAccesoCommand(_contratoVigente, id, version),
                new AnularParticipacionContratoAccesoCommandHandler(repositorio, ambito, db, usuario, tenant, reloj, permiso,
                    new TransaccionDeComando(db), ambito, db))
            : await EscrituraConFechaContrato.EjecutarAsync(db,
                new RetirarParticipacionContratoAccesoCommand(_contratoVigente, id, ayer, version),
                new RetirarParticipacionContratoAccesoCommandHandler(repositorio, ambito, db, usuario, tenant, reloj, permiso,
                    new TransaccionDeComando(db), ambito, db));

        rechazo.Should().Match<PostgresException>(e => e.SqlState == PostgresErrorCodes.CheckViolation
            && e.ConstraintName == "TR_ParticipacionesContratoAcceso_SalidaIrreversible");
        resultado.Error.Codigo.Should().Be("ContratoAcceso.TransicionNoPermitida");
        resultado.Error.Mensaje.Should().Be("La Empresa contratista ya ha empezado en el contrato de acceso: su participación se retira, no se anula.");
        db.ChangeTracker.HasChanges().Should().BeFalse();
        await using var lectura = Contexto(_propietario.Id, _administrador);
        var fila = await lectura.ParticipacionesContratoAcceso.SingleAsync(p => p.Id == id);
        fila.Estado.Should().Be(EstadoParticipacionContrato.Activa);
        fila.FechaRetirada.Should().BeNull();
        (await lectura.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente)).Version.Should().Be(version);
        (await lectura.RegistrosAuditoria.CountAsync()).Should().Be(trazas);
    }

    private sealed class RelojParticipaciones(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }

    [Fact]
    public async Task La_retirada_y_el_aviso_de_recalculo_se_confirman_o_revierten_juntos()
    {
        var hoy = DiaDeNegocio.Hoy();
        var tenant = new TenantActualAmbiental { TenantId = _propietario.Id };
        var usuario = new CurrentUserServiceFalso(_administrador, Roles.Administrador, _propietario.Id, papel: PapelActivo.TenantDeOrigen);
        await using var db = ContextoAuditado(tenant, usuario, _administrador);
        var repositorio = new ContratoAccesoRepository(db);
        var contrato = (await repositorio.ObtenerConParticipacionesPorIdAsync(_contratoVigente))!;
        var id = contrato.AnadirParticipacion(_segundaContratista, hoy.AddDays(-1)).Id;
        await db.SaveChangesAsync();
        var comando = new RetirarParticipacionContratoAccesoCommand(contrato.Id, id, hoy, contrato.Version);
        var cartera = new AlcanceDatosService(db, usuario, tenant, new SesionPrivilegiadaAusente());
        var handler = new RetirarParticipacionContratoAccesoCommandHandler(repositorio,
            cartera, db, usuario, tenant,
            TimeProvider.System, new AutorizacionInbound(usuario), new TransaccionDeComando(db), cartera, db);
        var avisos = db.EventosBandejaSalida.AsNoTracking().Where(e => e.Tipo == RecalcularCumplimientoInbound.TipoEstable);
        (await avisos.AnyAsync()).Should().BeFalse();
        db.ChangeTracker.Clear();
        await using (var transaccion = await db.Database.BeginTransactionAsync())
        {
            (await handler.Handle(comando, CancellationToken.None)).EsExitoso.Should().BeTrue();
            (await avisos.CountAsync()).Should().Be(1);
            await transaccion.RollbackAsync();
        }

        db.ChangeTracker.Clear();
        (await avisos.AnyAsync()).Should().BeFalse();
        (await handler.Handle(comando, CancellationToken.None)).EsExitoso.Should().BeTrue();
        await using var lectura = Contexto(_propietario.Id, _administrador);
        (await lectura.ParticipacionesContratoAcceso.SingleAsync(p => p.Id == id)).FechaRetirada.Should().Be(hoy);
        var aviso = await lectura.EventosBandejaSalida.SingleAsync(e => e.Tipo == RecalcularCumplimientoInbound.TipoEstable);
        aviso.TenantId.Should().Be(_propietario.Id);
        aviso.AgregadoId.Should().Be(contrato.Id);
        aviso.ClaveIdempotencia.Should().Be($"retirada:{id:D}");
        aviso.VersionEsquema.Should().Be(1);
        using var datos = JsonDocument.Parse(aviso.Payload);
        datos.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal(nameof(RecalcularCumplimientoInbound.ContratoAccesoId));
        datos.RootElement.GetProperty(nameof(RecalcularCumplimientoInbound.ContratoAccesoId)).GetGuid().Should().Be(contrato.Id);
    }

    [Theory]
    [InlineData(TratamientoRequisitosReingreso.Conservar)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar)]
    public async Task Anadir_retirar_y_anular_respetan_el_Tenant_propietario(TratamientoRequisitosReingreso eleccion)
    {
        var hoy = DiaDeNegocio.Hoy();
        var propia = new TenantActualAmbiental { TenantId = _propietario.Id };
        var ajena = new TenantActualAmbiental { TenantId = _ajeno.Id };
        var usuario = new CurrentUserServiceFalso(_administrador, Roles.Administrador, _propietario.Id, papel: PapelActivo.TenantDeOrigen);
        var autorizacion = new AutorizacionInbound(usuario);
        var antes = await LeerAsync();
        Denegado(await AnadirAsync(_contratoAjeno, _segundaContratista, hoy, antes.VersionAjena));
        Denegado(await AnadirAsync(_contratoVigente, _contratistaAjena, hoy, antes.Version));
        await ComprobarSinCambiosAsync(antes);

        var retirada = await AnadirAsync(_contratoVigente, _segundaContratista, hoy.AddDays(-1), antes.Version);
        retirada.EsExitoso.Should().BeTrue(because: Motivo(retirada));
        await SalirAsync(retirada.Valor, anular: false);
        // El alta debe seguir siendo futura cuando el disparador consulte el día de PostgreSQL.
        var trasRetirada = await LeerAsync();
        var intento = await AnadirAsync(_contratoVigente, _segundaContratista, hoy.AddDays(2), trasRetirada.Version);
        intento.Error.Codigo.Should().Be("ContratoAcceso.TransicionNoPermitida");
        await ComprobarSinCambiosAsync(trasRetirada);
        var anulada = await AnadirAsync(_contratoVigente, _segundaContratista, hoy.AddDays(2), trasRetirada.Version, eleccion);
        anulada.EsExitoso.Should().BeTrue(because: Motivo(anulada));
        await SalirAsync(anulada.Valor, anular: true);

        await using var lectura = Contexto(_propietario.Id, _administrador);
        var filas = await lectura.ParticipacionesContratoAcceso.Where(p => p.ContratoAccesoId == _contratoVigente).ToListAsync();
        filas.Should().HaveCount(3);
        filas.Single(p => p.Id == retirada.Valor).Estado.Should().Be(EstadoParticipacionContrato.Retirada);
        filas.Single(p => p.Id == retirada.Valor).TratamientoReingreso.Should().BeNull();
        var nueva = filas.Single(p => p.Id == anulada.Valor);
        nueva.Estado.Should().Be(EstadoParticipacionContrato.Anulada);
        nueva.TratamientoReingreso.Should().Be(eleccion);
        nueva.ReingresoPorUsuarioId.Should().Be(_administrador);
        nueva.ReingresoEnUtc.Should().NotBeNull();
        var trazas = await lectura.RegistrosAuditoria.Where(r => r.EntidadTipo == nameof(ParticipacionContratoAcceso)).ToListAsync();
        foreach (var id in new[] { retirada.Valor, anulada.Valor })
            trazas.Where(r => r.EntidadId == id).Select(r => r.Accion).Should().BeEquivalentTo(["Creado", "Modificado"]);

        static string Motivo(Result resultado) => resultado.EsExitoso ? "ok" : $"{resultado.Error.Codigo}: {resultado.Error.Mensaje}";

        static void Denegado(Result resultado)
        {
            resultado.EsExitoso.Should().BeFalse();
            resultado.Error.Codigo.Should().Be(ContratoAccesoErrores.NoEncontrado.Codigo);
        }

        async Task<Result<Guid>> AnadirAsync(Guid contrato, Guid empresa, DateOnly fecha, Guid version,
            TratamientoRequisitosReingreso? tratamiento = null)
        {
            await using var db = ContextoAuditado(propia, usuario, _administrador);
            await VerificarIdentidadAsync(db);
            var alcance = new AlcanceDatosService(db, usuario, propia, new SesionPrivilegiadaAusente());
            var alta = new AnadirParticipacionContratoAccesoCommandHandler(
                new ContratoAccesoRepository(db), db, db, alcance, usuario, propia, db, autorizacion, TimeProvider.System);
            return await alta.Handle(new(contrato, empresa, fecha, version, tratamiento), CancellationToken.None);
        }

        async Task SalirAsync(Guid id, bool anular)
        {
            var activa = await LeerAsync();
            activa.Filas.Should().ContainSingle(p => p.Id == id && p.EmpresaContratistaId == _segundaContratista
                && p.Estado == EstadoParticipacionContrato.Activa);
            // La misma participación y versión son válidas para su Tenant propietario inmediatamente después.
            Denegado(await EjecutarAsync(ajena, _administradorAjeno));
            await ComprobarSinCambiosAsync(activa);
            var propio = await EjecutarAsync(propia, _administrador);
            propio.EsExitoso.Should().BeTrue(because: Motivo(propio));

            async Task<Result> EjecutarAsync(TenantActualAmbiental tenant, Guid usuarioId)
            {
                var actor = new CurrentUserServiceFalso(usuarioId, Roles.Administrador, tenant.TenantId, papel: PapelActivo.TenantDeOrigen);
                await using var db = ContextoAuditado(tenant, actor, usuarioId);
                await VerificarIdentidadAsync(db);
                var alcance = new AlcanceDatosService(db, actor, tenant, new SesionPrivilegiadaAusente());
                var permiso = new AutorizacionInbound(actor);
                var repositorio = new ContratoAccesoRepository(db);
                return anular
                    ? await new AnularParticipacionContratoAccesoCommandHandler(repositorio, alcance, db, actor, tenant, TimeProvider.System, permiso,
                                new TransaccionDeComando(db), alcance, db)
                        .Handle(new(_contratoVigente, id, activa.Version), CancellationToken.None)
                    : await new RetirarParticipacionContratoAccesoCommandHandler(repositorio, alcance, db, actor, tenant, TimeProvider.System, permiso,
                                new TransaccionDeComando(db), alcance, db)
                        .Handle(new(_contratoVigente, id, hoy, activa.Version), CancellationToken.None);
            }
        }

        static async Task VerificarIdentidadAsync(CaeManagerDbContext db) =>
            (await db.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");

        async Task ComprobarSinCambiosAsync(FotoParticipaciones antesDeDenegar)
        {
            // Entity.Equals solo compara la identidad. También importan el estado y las fechas.
            (await LeerAsync()).Should().BeEquivalentTo(antesDeDenegar, opciones =>
                opciones.ComparingByMembers<ParticipacionContratoAcceso>());
        }

        async Task<FotoParticipaciones> LeerAsync()
        {
            await using var db = Contexto(_propietario.Id, _administrador);
            await using var otro = Contexto(_ajeno.Id, _administradorAjeno);
            return new(await db.ContratosAcceso.Where(c => c.Id == _contratoVigente).Select(c => c.Version).SingleAsync(),
                await db.ParticipacionesContratoAcceso.ToListAsync(),
                await otro.ContratosAcceso.Where(c => c.Id == _contratoAjeno).Select(c => c.Version).SingleAsync(),
                await otro.ParticipacionesContratoAcceso.ToListAsync(),
                await db.RegistrosAuditoria.Select(r => r.Id).ToListAsync(),
                await otro.RegistrosAuditoria.Select(r => r.Id).ToListAsync());
        }
    }

    private CaeManagerDbContext ContextoAuditado(TenantActualAmbiental tenant, CurrentUserServiceFalso usuario, Guid usuarioId)
    {
        // Auditoría debe añadir las trazas antes de que el interceptor de sellado les asigne el Tenant propietario.
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena))
            .AddInterceptors(
                new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(), usuario, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new AuditoriaInterceptor(new ActorParticipaciones(ActorAuditoria.Normal(usuarioId))),
                new TenantSelladoInterceptor(tenant), new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed record FotoParticipaciones(Guid Version, List<ParticipacionContratoAcceso> Filas,
        Guid VersionAjena, List<ParticipacionContratoAcceso> FilasAjenas, List<Guid> Auditoria, List<Guid> AuditoriaAjena);

    private sealed class ActorParticipaciones(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }
}
