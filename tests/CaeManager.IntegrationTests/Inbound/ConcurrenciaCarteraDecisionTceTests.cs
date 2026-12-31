using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Usuarios.Commands.EditarUsuario;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Plataforma;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.Infrastructure.Persistence.Seed;
using CaeManager.Infrastructure.Plataforma;
using CaeManager.IntegrationTests.Arranque;
using CaeManager.IntegrationTests.Operaciones;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound;

public class ConcurrenciaCarteraDecisionTceTests : IAsyncLifetime
{
    // Cada orden de confirmación necesita su propia Asignación de Cartera vigente.
    private readonly InboundDemoSeederFixture _datos = new();
    public Task InitializeAsync() => _datos.InitializeAsync();
    public Task DisposeAsync() => _datos.DisposeAsync();

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public Task La_decision_y_la_retirada_se_esperan_hasta_el_commit_de_quien_gana(bool ganaRetirada, bool porEquipo) =>
        ComprobarAsync(ganaRetirada ? Retirada.ExclusivoPrimero : Retirada.CompartidoPrimero, porEquipo);

    [Fact]
    public Task La_retirada_sin_exclusivo_mientras_la_funcion_espera_el_contrato_deshace_la_decision_sin_auditar() =>
        ComprobarAsync(Retirada.SinExclusivoDuranteLaEsperaDelContrato, porEquipo: false);

    private enum Retirada { ExclusivoPrimero, CompartidoPrimero, SinExclusivoDuranteLaEsperaDelContrato }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task La_decision_y_el_cambio_de_equipo_se_esperan_hasta_el_commit_de_quien_gana(bool ganaEdicion) =>
        ComprobarCambioDeEquipoAsync(ganaEdicion, incorporacionTardia: false);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Una_incorporacion_tardia_da_conflicto_y_al_repetir_la_decision_se_serializa_con_la_salida(bool ganaEdicion) =>
        ComprobarCambioDeEquipoAsync(ganaEdicion, incorporacionTardia: true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task La_decision_y_la_concesion_de_administrador_por_plataforma_se_esperan_hasta_el_commit(bool ganaConcesion) =>
        ComprobarCambioDeEquipoAsync(ganaConcesion, incorporacionTardia: false, porPlataforma: true);

    private async Task ComprobarCambioDeEquipoAsync(bool ganaEdicion, bool incorporacionTardia, bool porPlataforma = false)
    {
        var escenario = new EscenarioInbound(_datos);
        await using var control = escenario.Propietario();
        var gestora = await control.Users.IgnoreQueryFilters().SingleAsync(u => u.Email == InboundDemoSeeder.EmailGestoraTce);
        var actorId = await control.Users.IgnoreQueryFilters().Where(u => u.Email == InboundDemoSeeder.EmailAdministradorTce)
            .Select(u => u.Id).SingleAsync();
        var contrato = await control.ContratosAcceso.IgnoreQueryFilters().SingleAsync(c => c.Notas == InboundDemoSeeder.Contratos.MoncayoActivo);
        var asignacion = await control.AsignacionesTrabajadorContratoAcceso.IgnoreQueryFilters()
            .FirstAsync(a => a.ContratoAccesoId == contrato.Id && a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada);
        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limite.Token;
        var tenant = new TenantActualAmbiental { TenantId = contrato.TenantId };

        // La segunda cuenta del Tenant TCE edita como Administrador del Tenant. En la sesión
        // de decisión simula un Coordinador CAE cuya única cartera es la de la Gestora CAE.
        async Task EditarAsync(Guid? coordinadorId, AntesDelCommit? interceptor = null)
        {
            var editor = new CurrentUserServiceFalso(actorId, Roles.Administrador, contrato.TenantId, papel: PapelActivo.TenantDeOrigen);
            await using var contexto = escenario.Runtime(tenant, editor, interceptor);
            var servicios = new ServiceCollection();
            servicios.AddLogging();
            servicios.AddSingleton(contexto);
            servicios.AddIdentityCore<ApplicationUser>().AddRoles<IdentityRole<Guid>>().AddEntityFrameworkStores<CaeManagerDbContext>();
            await using var proveedor = servicios.BuildServiceProvider();
            using var ambito = proveedor.CreateScope();
            var usuarios = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var puerta = new PuertaAccesoDatos();
            var directorio = new DirectorioUsuariosTenant(usuarios, contexto, tenant, puerta, contexto, editor);
            var cuentas = new GestionCuentasUsuarioIdentity(usuarios, puerta, directorio, contexto);
            var vista = (await cuentas.ObtenerAsync(gestora.Id, ct))!;
            var edicion = await new EditarUsuarioCommandHandler(cuentas, editor, tenant, new TransaccionDeComando(contexto),
                    new AsignacionAutomaticaInerte(), new AdministradoresDelTenant(contexto, directorio), new BloqueoCarteraUsuario(contexto))
                .Handle(new EditarUsuarioCommand(gestora.Id, vista.NombreCompleto, Roles.GestorCae, coordinadorId, null, false, vista.Version), ct);
            edicion.EsExitoso.Should().BeTrue(edicion.Error.Mensaje);
        }

        await EditarAsync(actorId);
        var usuario = new CurrentUserServiceFalso(actorId, Roles.CoordinadorCae, contrato.TenantId, papel: PapelActivo.TenantDeOrigen);
        async Task<Result<ResultadoDecisionAsignacionTrabajador>> DecidirAsync(IInterceptor? interceptor = null)
        {
            await using var db = escenario.Runtime(tenant, usuario, interceptor);
            return await CrearDecisor(db, usuario, tenant, actorId).Handle(new DecidirAsignacionTrabajadorCommand(
                contrato.Id, asignacion.Id, DecisionAsignacionTrabajador.Rechazar,
                EstadoAsignacionTrabajadorContrato.Confirmada), ct);
        }

        if (incorporacionTardia)
        {
            // La Gestora CAE da visibilidad al leer el contrato, sale antes de enumerar el equipo
            // y regresa cuando la decisión ya espera por el Coordinador CAE, la única clave enumerada.
            await using var bloqueo = await control.Database.BeginTransactionAsync(ct);
            await new BloqueoCarteraUsuario(control).BloquearExclusivoAsync(actorId, ct);
            var pid = ((NpgsqlConnection)control.Database.GetDbConnection()).ProcessID;
            var intento = DecidirAsync(new CambioDeEquipoDuranteLaDecision(() => EditarAsync(null)));
            try
            {
                await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(escenario.Cadena, pid, intento,
                    "el equipo ya debe estar enumerado antes de reincorporar a la Gestora CAE");
                await EditarAsync(actorId);
                await bloqueo.CommitAsync(ct);
            }
            catch
            {
                await limite.CancelAsync();
                await bloqueo.RollbackAsync();
                await intento;
                throw;
            }

            var conflicto = await intento.WaitAsync(ct);
            await using var comprobacion = escenario.Propietario();
            await ComprobarDecisionAsync(comprobacion, asignacion, actorId, conflicto, DecisionAsignacionTrabajadorErrores.CambioDeEquipo);
            (await comprobacion.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == gestora.Id, ct))
                .CoordinadorUsuarioId.Should().Be(actorId);
        }

        var plataforma = porPlataforma ? await PrepararConcesionAsync(escenario, contrato.TenantId, ct) : null;
        async Task SalirDelEquipoAsync(AntesDelCommit? interceptor = null)
        {
            if (plataforma is null)
            {
                await EditarAsync(null, interceptor);
                return;
            }

            var actor = new CurrentUserServiceFalso(plataforma.ActorId, tenantOrigenId: TenantSeedData.IdPorDefecto);
            await using var db = escenario.Runtime(tenant, actor, interceptor, plataforma);
            await using var transaccion = await db.Database.BeginTransactionAsync(ct);
            var sello = await db.Users.Where(u => u.Id == gestora.Id).Select(u => u.ConcurrencyStamp).SingleAsync(ct);
            var concesion = await new ConcesionAdministradorPorPlataforma(db, new PuertaAccesoDatos())
                .ConcederAsync(plataforma.SesionId, gestora.Id, "Reposición del Administrador del Tenant TCE", contrato.TenantId, Roles.GestorCae, Guid.Parse(sello!), ct);
            concesion.EsExitoso.Should().BeTrue(concesion.Error.Mensaje);
            await transaccion.CommitAsync(ct);
        }

        // La Gestora CAE ya figura en el equipo que se bloquea.
        Result<ResultadoDecisionAsignacionTrabajador> resultado;
        if (ganaEdicion)
        {
            Task<Result<ResultadoDecisionAsignacionTrabajador>>? decision = null;
            await SalirDelEquipoAsync(new AntesDelCommit(pid =>
            {
                decision = DecidirAsync();
                return EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(escenario.Cadena, pid, decision,
                    "la decisión debe esperar al exclusivo de la Gestora CAE antes de volver a comprobar el equipo");
            }));
            decision.Should().NotBeNull("el cambio de equipo llegó al COMMIT");
            resultado = await decision!.WaitAsync(ct);
        }
        else
        {
            Task? cambio = null;
            resultado = await DecidirAsync(new AntesDelCommit(pid =>
            {
                cambio = SalirDelEquipoAsync();
                return EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(escenario.Cadena, pid, cambio,
                    "el cambio de equipo debe esperar al compartido incluso después de la última relectura y de la auditoría");
            }));
            cambio.Should().NotBeNull("la decisión llegó al COMMIT");
            await cambio!.WaitAsync(ct);
        }

        await using var lectura = escenario.Propietario();
        (await lectura.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == gestora.Id)).CoordinadorUsuarioId.Should().BeNull();
        if (porPlataforma)
        {
            var roles = await (from ur in lectura.UserRoles.IgnoreQueryFilters()
                               join rol in lectura.Roles on ur.RoleId equals rol.Id
                               where ur.UserId == gestora.Id
                               select rol.Name).ToListAsync(ct);
            roles.Should().Equal(Roles.Administrador);
        }
        (await lectura.AsignacionesCartera.IgnoreQueryFilters().AnyAsync(c => c.UsuarioId == gestora.Id && c.Estado == EstadoAsignacion.Vigente))
            .Should().BeTrue("la Gestora CAE conserva su cartera al salir del equipo");
        await ComprobarDecisionAsync(lectura, asignacion, actorId, resultado,
            ganaEdicion ? DecisionAsignacionTrabajadorErrores.NoEncontrada : null);
    }

    private sealed record SesionDePlataforma(Guid ActorId, Guid TenantId, Guid SesionId) : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => TenantId;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => SesionId;
    }

    private static async Task<SesionDePlataforma> PrepararConcesionAsync(EscenarioInbound escenario, Guid tce, CancellationToken ct)
    {
        await using var db = escenario.Propietario(TenantSeedData.IdPorDefecto);
        var actorId = Guid.NewGuid();
        var correo = "soporte@concesion-tce.test";
        db.Users.Add(new ApplicationUser
        {
            Id = actorId,
            TenantId = TenantSeedData.IdPorDefecto,
            NombreCompleto = "Soporte TALVEG",
            Email = correo,
            UserName = correo,
            NormalizedEmail = correo.ToUpperInvariant(),
            NormalizedUserName = correo.ToUpperInvariant(),
            TwoFactorEnabled = true,
        });
        var ahora = DateTime.UtcNow;
        var concesion = ConcesionPrivilegio.SobreTenants(actorId, CapacidadPrivilegio.ConcesionAdministrador,
            [tce], ahora.AddMinutes(-10), ahora.AddDays(1), concedidaPorUsuarioId: Guid.NewGuid());
        var sesion = SesionPrivilegiada.Abrir(concesion, tce, "Reposición del Administrador del Tenant TCE", ahora, TimeSpan.FromHours(1));
        db.ConcesionesPrivilegio.Add(concesion);
        db.SesionesPrivilegiadas.Add(sesion);
        await db.SaveChangesAsync(ct);
        return new SesionDePlataforma(actorId, tce, sesion.Id);
    }

    private static DecidirAsignacionTrabajadorCommandHandler CrearDecisor(
        CaeManagerDbContext db, CurrentUserServiceFalso usuario, TenantActualAmbiental tenant, Guid actorId)
    {
        var sesion = new SinSesionPrivilegiada();
        var alcance = new AlcanceDatosService(db, usuario, tenant, sesion);
        return new DecidirAsignacionTrabajadorCommandHandler(
            new AutorizacionInbound(usuario), alcance, sesion, new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(actorId)),
            new ContratoAccesoRepository(db), db, new DecisorAsignacionTrabajadorTceEnBase(db),
            new RegistroAccesoDatoSensibleRepository(db, NullLogger<RegistroAccesoDatoSensibleRepository>.Instance),
            new TransaccionDeComando(db, alcance), alcance);
    }

    private async Task ComprobarAsync(Retirada orden, bool porEquipo)
    {
        var ganaRetirada = orden != Retirada.CompartidoPrimero;
        var esperaContrato = orden == Retirada.SinExclusivoDuranteLaEsperaDelContrato;
        var escenario = new EscenarioInbound(_datos);
        await using var control = escenario.Propietario();
        var gestora = await control.Users.IgnoreQueryFilters().SingleAsync(u => u.Email == InboundDemoSeeder.EmailGestoraTce);
        var contrato = await control.ContratosAcceso.IgnoreQueryFilters().SingleAsync(c => c.Notas == InboundDemoSeeder.Contratos.MoncayoActivo);
        var asignacion = await control.AsignacionesTrabajadorContratoAcceso.IgnoreQueryFilters()
            .FirstAsync(a => a.ContratoAccesoId == contrato.Id && a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada);
        var cartera = await control.AsignacionesCartera.IgnoreQueryFilters()
            .SingleAsync(c => c.UsuarioId == gestora.Id && c.Estado == EstadoAsignacion.Vigente);
        var actorId = gestora.Id;
        if (porEquipo)
        {
            // La segunda cuenta del Tenant TCE actúa como Coordinador CAE en el doble de sesión.
            actorId = await control.Users.IgnoreQueryFilters().Where(u => u.Email == InboundDemoSeeder.EmailAdministradorTce)
                .Select(u => u.Id).SingleAsync();
            gestora.CoordinadorUsuarioId = actorId;
            await control.SaveChangesAsync();
        }

        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limite.Token;
        await using var retirada = await control.Database.BeginTransactionAsync(ct);
        var pidRetirada = ((NpgsqlConnection)control.Database.GetDbConnection()).ProcessID;

        // En los casos con exclusivo simulamos sobre la cartera interna de la Gestora CAE
        // el protocolo de retirada de carteras externas.
        async Task RetirarAsync()
        {
            if (!esperaContrato)
                await new BloqueoCarteraUsuario(control).BloquearExclusivoAsync(gestora.Id, ct);
            cartera.Cerrar(MotivoCierreAsignacion.Revocada, DateTime.UtcNow);
            await control.SaveChangesAsync(ct);
        }

        // En el Tenant de origen sí cuenta la cartera. Con papel Inbound rige la Asignación de Operación.
        var usuario = new CurrentUserServiceFalso(actorId, porEquipo ? Roles.CoordinadorCae : Roles.GestorCae,
            contrato.TenantId, papel: PapelActivo.TenantDeOrigen);
        var tenant = new TenantActualAmbiental { TenantId = contrato.TenantId };
        Task? escritura = null;
        var antesDelCommit = new AntesDelCommit(async pidDecision =>
        {
            // Después de la última relectura y de la auditoría. El COMMIT debe poder liberar al escritor.
            escritura = RetirarAsync();
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(escenario.Cadena, pidDecision, escritura,
                "la retirada debe esperar al bloqueo compartido hasta el COMMIT de la decisión");
        });
        await using var db = escenario.Runtime(tenant, usuario, ganaRetirada ? null : antesDelCommit);
        var handler = CrearDecisor(db, usuario, tenant, actorId);

        if (orden == Retirada.ExclusivoPrimero)
            await RetirarAsync();
        else if (esperaContrato)
            await control.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM public.\"ContratosAcceso\" WHERE \"Id\" = {contrato.Id} FOR NO KEY UPDATE", ct);

        // Rechazar una asignación confirmada produce una transición y una auditoría observables.
        var decision = handler.Handle(new DecidirAsignacionTrabajadorCommand(
            contrato.Id, asignacion.Id, DecisionAsignacionTrabajador.Rechazar,
                EstadoAsignacionTrabajadorContrato.Confirmada), ct);
        if (ganaRetirada)
        {
            try
            {
                await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(escenario.Cadena, pidRetirada, decision, esperaContrato
                    ? "la función debe estar esperando al contrato antes de retirar la cartera"
                    : "la decisión debe esperar al exclusivo de cartera aunque el contrato esté libre");
                // Si la función espera al contrato, la primera relectura ya pasó. Solo la segunda verá el cierre.
                if (esperaContrato)
                    await RetirarAsync();
                await retirada.CommitAsync(ct);
            }
            catch
            {
                await limite.CancelAsync();
                await retirada.RollbackAsync();
                await decision;
                throw;
            }
        }

        var resultado = await decision.WaitAsync(ct);
        if (!ganaRetirada)
        {
            escritura.Should().NotBeNull("la decisión llegó al COMMIT");
            await escritura!.WaitAsync(ct);
            await retirada.CommitAsync(ct);
        }
        await using var lectura = escenario.Propietario();
        (await lectura.AsignacionesCartera.IgnoreQueryFilters().SingleAsync(c => c.Id == cartera.Id))
            .Estado.Should().Be(EstadoAsignacion.Cerrada);
        await ComprobarDecisionAsync(lectura, asignacion, actorId, resultado,
            ganaRetirada ? DecisionAsignacionTrabajadorErrores.NoEncontrada : null);
    }

    private static async Task ComprobarDecisionAsync(CaeManagerDbContext lectura, AsignacionTrabajadorContratoAcceso asignacion,
        Guid actorId, Result<ResultadoDecisionAsignacionTrabajador> resultado, Error? errorEsperado)
    {
        var actual = await lectura.AsignacionesTrabajadorContratoAcceso.IgnoreQueryFilters().SingleAsync(a => a.Id == asignacion.Id);
        var auditorias = await lectura.RegistrosAuditoria.IgnoreQueryFilters().Where(r =>
            r.TenantId == asignacion.TenantTceId && r.EntidadId == asignacion.Id &&
            r.Accion == RegistroAuditoria.AccionAsignacionRechazada).Select(r => r.ActorRealUsuarioId).ToListAsync();

        if (errorEsperado is not null)
        {
            resultado.EsFallido.Should().BeTrue();
            resultado.Error.Should().Be(errorEsperado);
            actual.Estado.Should().Be(EstadoAsignacionTrabajadorContrato.Confirmada);
            actual.DecididaEnUtc.Should().Be(asignacion.DecididaEnUtc);
            auditorias.Should().BeEmpty();
        }
        else
        {
            resultado.EsExitoso.Should().BeTrue();
            resultado.Valor.Should().Be(ResultadoDecisionAsignacionTrabajador.Rechazada);
            actual.Estado.Should().Be(EstadoAsignacionTrabajadorContrato.Rechazada);
            auditorias.Should().ContainSingle().Which.Should().Be(actorId);
        }
    }

    private sealed class CambioDeEquipoDuranteLaDecision(Func<Task> salir) : DbTransactionInterceptor
    {
        public override async ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection,
            TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            await salir();
            return result;
        }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            // Si el intento indebido llega al COMMIT, reproduce la salida tras la última relectura.
            await salir();
            return result;
        }
    }

    private sealed class AntesDelCommit(Func<int, Task> ejecutar) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            await ejecutar(((NpgsqlConnection)transaction.Connection!).ProcessID);
            return result;
        }
    }

    private sealed class SinSesionPrivilegiada : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);
        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            ObtenerAsync(cancellationToken);
    }
}

internal sealed class EscenarioInbound(InboundDemoSeederFixture datos)
{
    internal string Cadena => datos.Arnes.CadenaPropietario;

    internal CaeManagerDbContext Propietario(Guid? tenantId = null)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(Cadena)
            .AddInterceptors(new TenantSelladoInterceptor(tenant), new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    internal CaeManagerDbContext Runtime(TenantActualAmbiental tenant, ICurrentUserService usuario, IInterceptor? adicional = null,
        IClienteActivoSeleccionado? seleccion = null)
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(Cadena))
            .AddInterceptors(new TenantSelladoInterceptor(tenant), new TenantRlsConnectionInterceptor(
                tenant, seleccion ?? new SinSeleccion(), usuario, BaseDatosPostgresDePruebas.FirmanteContextoRls), new ConcurrenciaOptimistaInterceptor());
        if (adicional is not null) opciones.AddInterceptors(adicional);
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    internal sealed class SinSeleccion : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
