using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActividadesContrato;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActualizarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnadirParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnularParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CancelarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.EliminarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.FijarCondicionesContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.InvitarAlAltaTec;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RenovarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RetirarParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

public partial class ContratosAccesoBajoRuntimeTests
{
    [Fact]
    public async Task Editar_el_fin_carga_las_participaciones_y_rechaza_acortarlo_sin_texto_nuevo()
    {
        var hoy = DiaDeNegocio.Hoy();
        Guid participacionId;
        Guid version;
        await using (var alta = Contexto(_propietario.Id, _administrador))
        {
            var contrato = await alta.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoVigente);
            participacionId = contrato.AnadirParticipacion(_segundaContratista, hoy.AddDays(3)).Id;
            await alta.SaveChangesAsync();
            version = contrato.Version;
        }

        await using var edicion = Contexto(_propietario.Id, _administrador);
        var resultado = await CambiarFinAsync(edicion, false, hoy, version);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.FechaFinInvalida");
        resultado.Error.Should().Be(ContratoAccesoErrores.FinAnteriorAUnaParticipacion);
        resultado.Error.Mensaje.Should().NotContain(participacionId.ToString());
        edicion.ChangeTracker.HasChanges().Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_version_vista_permite_guardar_y_distingue_la_antigua_de_la_ausente(bool renovar)
    {
        await using var pantalla = Contexto(_propietario.Id, _administrador);
        var inicial = await LeerAsync(pantalla);
        inicial.Version.Should().NotBeEmpty();
        var fin = DiaDeNegocio.Hoy().AddDays(40);

        await using var otro = Contexto(_propietario.Id, _administrador);
        (await CambiarFinAsync(otro, renovar, fin, inicial.Version)).EsExitoso.Should().BeTrue();
        var confirmado = await LeerAsync(otro);
        confirmado.Version.Should().NotBeEmpty().And.NotBe(inicial.Version);
        confirmado.FechaFin.Should().Be(fin);

        // La pantalla no deja una entidad seguida. El manejador lee la versión nueva y EF aceptaría el segundo cambio.
        var antigua = await CambiarFinAsync(pantalla, renovar, fin.AddDays(1), inicial.Version);
        antigua.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        var ausente = await CambiarFinAsync(pantalla, renovar, fin.AddDays(1), Guid.Empty);
        ausente.Error.Codigo.Should().Be("ContratoAcceso.VersionRequerida");
        pantalla.ChangeTracker.HasChanges().Should().BeFalse();

        await using var lectura = Contexto(_propietario.Id, _administrador);
        var final = await LeerAsync(lectura);
        final.Version.Should().Be(confirmado.Version);
        final.FechaFin.Should().Be(fin);
        var cambio = await lectura.HistorialVigenciaContratos.SingleAsync(h => h.ContratoAccesoId == _contratoVigente);
        cambio.Origen.Should().Be(renovar ? OrigenCambioVigencia.Renovacion : OrigenCambioVigencia.Edicion);
        cambio.FechaFinAnterior.Should().Be(inicial.FechaFin);
        cambio.FechaFinNueva.Should().Be(fin);

        Task<ContratoAcceso> LeerAsync(CaeManagerDbContext db) =>
            db.ContratosAcceso.AsNoTracking().SingleAsync(c => c.Id == _contratoVigente);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Solo_la_version_vista_valida_llega_al_conflicto_de_EF_al_guardar(bool renovar)
    {
        var carrera = new CambiaNotasAlGuardar(() => Contexto(_propietario.Id, _administrador), _contratoVigente, _administrador);
        await using var escritura = Contexto(_propietario.Id, _administrador, carrera);
        var inicial = await escritura.ContratosAcceso.AsNoTracking().SingleAsync(c => c.Id == _contratoVigente);
        var fin = DiaDeNegocio.Hoy().AddDays(40);

        var ausente = await CambiarFinAsync(escritura, renovar, fin, Guid.Empty);
        ausente.Error.Codigo.Should().Be("ContratoAcceso.VersionRequerida");

        var guardar = () => CambiarFinAsync(escritura, renovar, fin, inicial.Version);
        var error = (await guardar.Should().ThrowAsync<DbUpdateConcurrencyException>()).Which;
        error.Entries.Select(e => e.Entity).OfType<ContratoAcceso>().Should().Contain(c => c.Id == _contratoVigente);

        await using var lectura = Contexto(_propietario.Id, _administrador);
        var final = await lectura.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
        final.Notas.Should().Be("Cambio concurrente");
        final.Version.Should().NotBe(inicial.Version);
        final.FechaFin.Should().Be(inicial.FechaFin);
        (await lectura.HistorialVigenciaContratos.AnyAsync(h => h.ContratoAccesoId == _contratoVigente)).Should().BeFalse();
    }

    [Fact]
    public async Task Tras_el_conflicto_al_guardar_se_puede_recargar_la_ficha_y_renovar_en_el_mismo_contexto()
    {
        await using (var siembra = Contexto(_propietario.Id))
        {
            siembra.ProductosContratados.Add(ProductoInbound(DateTime.UtcNow));
            await siembra.SaveChangesAsync();
        }

        var carrera = new CambiaNotasAlGuardar(() => Contexto(_propietario.Id, _administrador), _contratoVigente, _administrador);
        await using var proveedor = AplicacionInvitaciones(TimeProvider.System, new TransporteInvitacion(this), interceptorDeGuardado: carrera);
        await using var circuito = proveedor.CreateAsyncScope();
        var mediador = circuito.ServiceProvider.GetRequiredService<ISender>();
        var contexto = circuito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var ficha = new ObtenerContratoAccesoPorIdQuery(_contratoVigente);
        var inicial = (await mediador.Send(ficha))!;
        var fin = DiaDeNegocio.Hoy().AddDays(40);
        var renovar = new RenovarContratoAccesoCommand(_contratoVigente, fin, inicial.Version);

        var fallo = await mediador.Send(renovar);
        fallo.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        contexto.ChangeTracker.HasChanges().Should().BeFalse();

        var actual = (await mediador.Send(ficha))!;
        actual.Version.Should().NotBe(inicial.Version);
        actual.FechaFin.Should().Be(inicial.FechaFin);
        (await mediador.Send(renovar with { Version = actual.Version })).EsExitoso.Should().BeTrue();

        await using var lectura = Contexto(_propietario.Id, _administrador);
        var confirmado = await lectura.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
        confirmado.Notas.Should().Be("Cambio concurrente");
        confirmado.FechaFin.Should().Be(fin);
        var cambio = await lectura.HistorialVigenciaContratos.SingleAsync(h => h.ContratoAccesoId == _contratoVigente);
        cambio.FechaFinAnterior.Should().Be(inicial.FechaFin);
        cambio.FechaFinNueva.Should().Be(fin);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Renovar_o_cerrar_acepta_la_version_actual_aunque_el_contexto_siga_la_anterior(bool renovar)
    {
        await using var pantalla = Contexto(_propietario.Id, _administrador);
        var seguido = await pantalla.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
        var hoy = DiaDeNegocio.Hoy();
        await using var otro = Contexto(_propietario.Id, _administrador);
        (await CambiarFinAsync(otro, false, hoy.AddDays(40), seguido.Version)).EsExitoso.Should().BeTrue();
        var version = await pantalla.ContratosAcceso.Where(c => c.Id == _contratoVigente).Select(c => c.Version).SingleAsync();
        version.Should().NotBe(seguido.Version);

        var resultado = renovar
            ? await CambiarFinAsync(pantalla, true, hoy.AddDays(50), version)
            : await CerrarAsync(pantalla, _propietario.Id, _administrador, new(_contratoVigente, hoy, version));
        resultado.EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Con_dos_participaciones_precargadas_si_otro_contexto_retira_una_no_se_puede_retirar_la_ultima()
    {
        var hoy = DiaDeNegocio.Hoy();
        await using var pantalla = Contexto(_propietario.Id, _administrador);
        var seguido = await pantalla.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoVigente);
        var ultima = seguido.AnadirParticipacion(_segundaContratista, hoy.AddDays(-1));
        await pantalla.SaveChangesAsync();

        await using (var otro = Contexto(_propietario.Id, _administrador))
        {
            var contrato = await otro.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoVigente);
            contrato.RetirarParticipacion(_contratista, hoy, _administrador, DateTime.UtcNow);
            await otro.SaveChangesAsync();
        }

        var usuario = new CurrentUserServiceFalso(_administrador, Roles.Administrador, _propietario.Id, papel: PapelActivo.TenantDeOrigen);
        var tenant = new TenantActualAmbiental { TenantId = _propietario.Id };
        var cartera = new AlcanceDatosService(pantalla, usuario, tenant, new SesionPrivilegiadaAusente());
        var permiso = new AutorizacionInbound(usuario);
        var ficha = new ObtenerContratoAccesoPorIdQueryHandler(pantalla, cartera, PoliticaNotaInternaPruebas.Con(Roles.Administrador), permiso);
        var actual = (await ficha.Handle(new(_contratoVigente), default))!;
        actual.Version.Should().NotBe(seguido.Version);
        actual.Participaciones.Single(p => p.Estado == EstadoParticipacionContrato.Activa).Id.Should().Be(ultima.Id);
        pantalla.ParticipacionesContratoAcceso.Local.Count(p => p.ContratoAccesoId == _contratoVigente && p.EstaActiva).Should().Be(2);

        var retirar = new RetirarParticipacionContratoAccesoCommandHandler(new ContratoAccesoRepository(pantalla),
            cartera, pantalla, usuario, tenant, TimeProvider.System, permiso,
                new TransaccionDeComando(pantalla), cartera, pantalla);
        var resultado = await retirar.Handle(new(_contratoVigente, ultima.Id, hoy, actual.Version), default);

        resultado.Error.Codigo.Should().Be("ContratoAcceso.TransicionNoPermitida");
        resultado.Error.Mensaje.Should().Contain("conserva al menos una Empresa contratista");
        pantalla.ChangeTracker.HasChanges().Should().BeFalse();
        (await ficha.Handle(new(_contratoVigente), default))!.Version.Should().Be(actual.Version);
    }

    [Theory]
    [InlineData("condiciones")]
    [InlineData("cancelar")]
    [InlineData("eliminar")]
    [InlineData("vincular por CIF")]
    [InlineData("invitar al alta")]
    [InlineData("vincular como en contrato")]
    [InlineData("añadir participación")]
    [InlineData("retirar participación")]
    [InlineData("anular participación")]
    public async Task Tras_otra_edicion_del_contrato_se_distingue_la_version_antigua_de_la_ausente(string accion)
    {
        var hoy = DiaDeNegocio.Hoy();
        var id = _contratoVigente;
        Guid participacionId = default;
        if (accion is "cancelar" or "eliminar")
        {
            await using var alta = Contexto(_propietario.Id, _administrador);
            var futuro = ContratoAcceso.Crear(_cliente, _centro, _segundaContratista, hoy.AddDays(5), null, null);
            alta.ContratosAcceso.Add(futuro);
            await alta.SaveChangesAsync();
            id = futuro.Id;
        }
        if (accion is "retirar participación" or "anular participación")
        {
            await using var alta = Contexto(_propietario.Id, _administrador);
            var contrato = await alta.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == id);
            participacionId = contrato.AnadirParticipacion(_segundaContratista, hoy.AddDays(accion == "anular participación" ? 1 : -1)).Id;
            await alta.SaveChangesAsync();
        }

        await using var pantalla = Contexto(_propietario.Id, _administrador);
        var inicial = await pantalla.ContratosAcceso.AsNoTracking().SingleAsync(c => c.Id == id);
        inicial.Version.Should().NotBeEmpty();
        // TransaccionDeComando conserva el seguimiento tras confirmar un comando anterior.
        await pantalla.ContratosAcceso.Include(c => c.Participaciones).Where(c => c.Id == id).LoadAsync();
        await using var otro = Contexto(_propietario.Id, _administrador);
        var editado = await otro.ContratosAcceso.SingleAsync(c => c.Id == id);
        editado.Actualizar(editado.FechaFin, CambioNotasContrato.Fijar("Cambio concurrente"), _administrador, DateTime.UtcNow);
        await otro.SaveChangesAsync();
        editado.Version.Should().NotBeEmpty().And.NotBe(inicial.Version);

        var usuario = new CurrentUserServiceFalso(_administrador, Roles.Administrador, _propietario.Id, papel: PapelActivo.TenantDeOrigen);
        var tenant = new TenantActualAmbiental { TenantId = _propietario.Id };
        var cartera = new AlcanceDatosService(pantalla, usuario, tenant, new SesionPrivilegiadaAusente());
        var permiso = new AutorizacionInbound(usuario);
        var repo = new ContratoAccesoRepository(pantalla);
        (await EjecutarAsync(inicial.Version)).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await EjecutarAsync(Guid.Empty)).Error.Codigo.Should().Be("ContratoAcceso.VersionRequerida");
        pantalla.ChangeTracker.HasChanges().Should().BeFalse();

        await using var lectura = Contexto(_propietario.Id, _administrador);
        var final = await lectura.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == id);
        final.Version.Should().Be(editado.Version);
        final.Notas.Should().Be("Cambio concurrente");
        final.Participaciones.Should().HaveCount(participacionId == default ? 1 : 2).And.OnlyContain(p => p.EstaActiva);

        async Task<Result> EjecutarAsync(Guid version) => accion switch
        {
            "invitar al alta" => await InvitarAsync(version),
            "condiciones" => await new FijarCondicionesContratoAccesoCommandHandler(repo, cartera, pantalla, permiso,
                new TransaccionDeComando(pantalla), cartera, pantalla, tenant, usuario, TimeProvider.System)
                .Handle(new(id, new(Tipo: TipoContratoAcceso.Obra), version), CancellationToken.None),
            "cancelar" => await new CancelarContratoAccesoCommandHandler(repo, pantalla, cartera, pantalla, TimeProvider.System, permiso)
                .Handle(new(id, version), CancellationToken.None),
            "eliminar" => await new EliminarContratoAccesoCommandHandler(repo, cartera, pantalla, usuario, TimeProvider.System, permiso)
                .Handle(new(id, version), CancellationToken.None),
            "vincular por CIF" => await new VincularTenantContratistaCommandHandler(repo, cartera, permiso,
                new VinculoContratoPorCifEnBase(pantalla, new ActorAuditoriaFijoFalso()), cartera)
                .Handle(new(id, version, "B10380194"), CancellationToken.None),
            "vincular como en contrato" => await new VincularComoEnContratoCommandHandler(repo, pantalla, cartera, pantalla, permiso,
                new TenantTecDeReferenciaElegibleEnBase(pantalla), new BloqueoEmpresaContratistaDelAtajoEnBase(pantalla), cartera)
                .Handle(new(id, version, "B10380194"), CancellationToken.None),
            "añadir participación" => await new AnadirParticipacionContratoAccesoCommandHandler(repo, pantalla, pantalla, cartera, usuario, tenant, pantalla, permiso, TimeProvider.System)
                .Handle(new(id, _segundaContratista, hoy, version), CancellationToken.None),
            "retirar participación" => await new RetirarParticipacionContratoAccesoCommandHandler(repo, cartera, pantalla, usuario, tenant, TimeProvider.System, permiso,
                new TransaccionDeComando(pantalla), cartera, pantalla)
                .Handle(new(id, participacionId, hoy, version), CancellationToken.None),
            "anular participación" => await new AnularParticipacionContratoAccesoCommandHandler(repo, cartera, pantalla, usuario, tenant, TimeProvider.System, permiso,
                new TransaccionDeComando(pantalla), cartera, pantalla)
                .Handle(new(id, participacionId, version), CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(accion))
        };

        async Task<Result> InvitarAsync(Guid version)
        {
            await using var proveedor = AplicacionInvitaciones(TimeProvider.System, new TransporteInvitacion(this));
            await using var ambito = proveedor.CreateAsyncScope();
            var handler = new InvitarAlAltaTecCommandHandler(
                repo,
                cartera,
                permiso,
                cartera,
                new BloqueoEmpresaContratistaDelAtajoEnBase(pantalla),
                ambito.ServiceProvider.GetRequiredService<PuedeConsultarInvitacionesAltaTec>(),
                new InvitacionAltaTecRepository(pantalla),
                pantalla,
                new TransaccionDeComando(pantalla),
                ambito.ServiceProvider.GetRequiredService<ISender>(),
                ambito.ServiceProvider.GetRequiredService<ICorreoInvitacionAltaTec>(),
                TimeProvider.System,
                ambito.ServiceProvider.GetRequiredService<ILogger<InvitarAlAltaTecCommandHandler>>());
            return await handler.Handle(new(id, version), CancellationToken.None);
        }
    }

    [Fact]
    public async Task Quitar_tras_otro_cierre_distingue_la_version_antigua_de_la_ausente_de_la_actividad()
    {
        var hoy = DiaDeNegocio.Hoy();
        var actividad = new ActividadCatalogo("actividad-version", "Actividad de prueba");
        await using (var alta = Contexto(_propietario.Id))
        {
            alta.CatalogoActividades.Add(actividad);
            await alta.SaveChangesAsync();
        }
        await using var pantalla = Contexto(_propietario.Id, _administrador);
        var inicial = ActividadContrato.Anadir(_contratoVigente, actividad, _administrador);
        pantalla.ActividadesContrato.Add(inicial);
        await pantalla.SaveChangesAsync();
        pantalla.ChangeTracker.Clear();
        // Se conserva la versión seguida en pantalla mientras otra sesión cierra la actividad.
        var vista = await pantalla.ActividadesContrato.AsTracking().SingleAsync(a => a.Id == inicial.Id);
        vista.Version.Should().NotBeEmpty();

        await using var otro = Contexto(_propietario.Id, _administrador);
        var contrato = await otro.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
        var cerrada = await otro.ActividadesContrato.SingleAsync(a => a.Id == vista.Id);
        cerrada.Cerrar(contrato, hoy, "Cierre concurrente", _administrador, DateTime.UtcNow);
        await otro.SaveChangesAsync();
        cerrada.Version.Should().NotBeEmpty().And.NotBe(vista.Version);

        var usuario = new CurrentUserServiceFalso(_administrador, Roles.Administrador, _propietario.Id, papel: PapelActivo.TenantDeOrigen);
        var tenant = new TenantActualAmbiental { TenantId = _propietario.Id };
        var cartera = new AlcanceDatosService(pantalla, usuario, tenant, new SesionPrivilegiadaAusente());
        var quitar = new QuitarActividadContratoCommandHandler(new ContratoAccesoRepository(pantalla), new ActividadContratoRepository(pantalla),
            cartera, usuario, pantalla, TimeProvider.System, new AutorizacionInbound(usuario), tenant,
            new InvalidadorAlcanceInerte(), pantalla, new TransaccionDeComando(pantalla));
        (await QuitarAsync(vista.Version)).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await QuitarAsync(Guid.Empty)).Error.Codigo.Should().Be("ContratoAcceso.VersionRequerida");
        pantalla.ChangeTracker.HasChanges().Should().BeFalse();
        await using var lectura = Contexto(_propietario.Id, _administrador);
        var final = await lectura.ActividadesContrato.SingleAsync(a => a.Id == vista.Id);
        final.Version.Should().Be(cerrada.Version);
        final.MotivoCierre.Should().Be("Cierre concurrente");

        Task<Result> QuitarAsync(Guid version) =>
            quitar.Handle(new(vista.Id, hoy.AddDays(1), "Segundo cierre", version), CancellationToken.None);
    }

    private Task<Result> CambiarFinAsync(CaeManagerDbContext db, bool renovar, DateOnly fin, Guid version, CancellationToken ct = default)
    {
        var usuario = new CurrentUserServiceFalso(_administrador, Roles.Administrador, _propietario.Id, papel: PapelActivo.TenantDeOrigen);
        var tenant = new TenantActualAmbiental { TenantId = _propietario.Id };
        var alcance = new AlcanceDatosService(db, usuario, tenant, new SesionPrivilegiadaAusente());
        var autorizacion = new AutorizacionInbound(usuario);
        var repositorio = new ContratoAccesoRepository(db);
        return renovar
            ? new RenovarContratoAccesoCommandHandler(repositorio, alcance, db, usuario, TimeProvider.System, autorizacion,
                db, tenant, new TransaccionDeComando(db), alcance)
                .Handle(new(_contratoVigente, fin, version), ct)
            : new ActualizarContratoAccesoCommandHandler(repositorio, alcance, db, usuario, TimeProvider.System, autorizacion,
                new PoliticaNotaInterna(usuario, new SesionPrivilegiadaAusente(), tenant), new TransaccionDeComando(db),
                alcance, db, tenant)
                .Handle(new(_contratoVigente, fin, CambioNotasContrato.Fijar("Edición"), version), ct);
    }

    private sealed class CambiaNotasAlGuardar(Func<CaeManagerDbContext> abrir, Guid contratoId, Guid usuarioId) : SaveChangesInterceptor
    {
        private bool _yaCambio;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_yaCambio || eventData.Context?.ChangeTracker.Entries<ContratoAcceso>()
                .Any(e => e.Entity.Id == contratoId && e.State == EntityState.Modified) != true)
                return result;

            _yaCambio = true;
            await using var otro = abrir();
            var contrato = await otro.ContratosAcceso.SingleAsync(c => c.Id == contratoId, cancellationToken);
            contrato.Actualizar(contrato.FechaFin, CambioNotasContrato.Fijar("Cambio concurrente"), usuarioId, DateTime.UtcNow);
            await otro.SaveChangesAsync(cancellationToken);
            return result;
        }
    }
}
