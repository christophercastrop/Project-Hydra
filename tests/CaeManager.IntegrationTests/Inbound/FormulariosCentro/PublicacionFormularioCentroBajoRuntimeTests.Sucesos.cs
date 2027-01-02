using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using CaeManager.Infrastructure.BandejaSalida;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.FormulariosCentro;

public partial class PublicacionFormularioCentroBajoRuntimeTests
{
    [Fact]
    public async Task Una_zona_sigue_paralizada_hasta_resolver_y_cerrar_el_ultimo_suceso()
    {
        await using var db = Contexto(_tce.Id, _usuario);
        var centro = _requisitos.CentroId!.Value;
        var zona = new ZonaTrabajoCentro(centro, "Nave", _usuario, DateTime.UtcNow);
        db.Add(zona);
        await db.SaveChangesAsync();
        var matrices = new MatricesConcurrenciaCentro(db);
        var plan = new PlanificacionCentro(db);
        var sucesos = new SucesosPreventivosCentro(db, new BandejaSalidaEventos(db, TimeProvider.System));
        var usuario = new CurrentUserServiceFalso(_usuario, Roles.Administrador, tenantOrigenId: _tce.Id);
        var tenant = new TenantActualAmbiental { TenantId = _tce.Id };
        var puerta = new AutorizacionInboundQuePermite();
        var invalidar = new InvalidadorAlcanceInerte();
        var alcance = new AlcanceDatosServiceFalso();
        var editar = new GestionarSucesoCentroCommandHandler(puerta, matrices, plan, sucesos, db, alcance, invalidar,
            tenant, usuario, new Linea(true), new TransaccionDeComando(db), TimeProvider.System);
        var lector = new ObtenerSucesosCentroQueryHandler(sucesos, plan, db, alcance, puerta,
            new Linea(true), invalidar, tenant, usuario, new RelojDePrueba.RelojFijo(DateTimeOffset.UtcNow), matrices);
        var hora = DateTime.UtcNow.AddMinutes(-1);
        hora = hora.AddTicks(-(hora.Ticks % 10));
        var consulta = new ObtenerSucesosCentroQuery(centro, DiaDeNegocio.De(hora));
        async Task<SucesoPreventivoDto> Leer(Guid id) =>
            (await lector.Handle(consulta, default))!.AbiertosUOcurridosElDia.Single(s => s.Id == id);
        var abrir = new RegistrarSuceso(zona.Id, TipoSucesoPreventivo.Paralizacion, hora, "Acceso al muelle");
        foreach (var limite in new[] { DateOnly.MinValue, DateOnly.MaxValue })
        {
            var invalida = abrir with { OcurridoEnUtc = limite.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Utc) };
            (await editar.Handle(new(centro, invalida), default)).Error.Should().Be(GestionarSucesoCentroCommandHandler.NoValida);
            (await lector.Handle(new(centro, limite), default)).Should().BeNull();
        }
        var visibles = new List<Guid> { centro };
        var sinCartera = new GestionarSucesoCentroCommandHandler(puerta, matrices, plan, sucesos, db,
            new AlcanceDatosServiceFalso(centroIds: visibles), new RevocarAlReleer(visibles, 3), tenant, usuario,
            new Linea(true), new TransaccionDeComando(db), TimeProvider.System);
        (await sinCartera.Handle(new(centro, abrir), default)).EsExitoso.Should().BeFalse();
        (await lector.Handle(consulta, default))!.AbiertosUOcurridosElDia.Should().BeEmpty();
        var primero = (await editar.Handle(new(centro, abrir), default)).Valor;
        var segundo = (await editar.Handle(new(centro, abrir with { Tipo = TipoSucesoPreventivo.Incidente }), default)).Valor;
        var version = (await Leer(segundo)).Version;
        (await editar.Handle(new(centro, new ParalizarZona(segundo, version)), default)).EsExitoso.Should().BeTrue();
        foreach (var id in new[] { primero, segundo })
        {
            var actual = await Leer(id);
            (await editar.Handle(new(centro, new CerrarSuceso(id, actual.Version)), default)).EsExitoso.Should().BeFalse();
            var nueva = new AnadirMedidaCorrectora(id, actual.Version, "Aislar");
            (await editar.Handle(new(centro, nueva), default)).EsExitoso.Should().BeTrue();
            (await editar.Handle(new(centro, nueva), default)).EsExitoso.Should().BeFalse();
            actual = await Leer(id);
            var resolver = new ResolverMedidaCorrectora(id, actual.Version, actual.Medidas.Single().Id, "Aislamiento verificado");
            (await editar.Handle(new(centro, resolver), default)).EsExitoso.Should().BeTrue();
            (await lector.Handle(consulta, default))!.ZonasConParalizacionAbierta.Should().Equal(zona.Id);
            var cerrar = new CerrarSuceso(id, (await Leer(id)).Version);
            (await editar.Handle(new(centro, cerrar), default)).EsExitoso.Should().BeTrue();
            (await lector.Handle(consulta, default))!.ZonasConParalizacionAbierta.Should().HaveCount(id == primero ? 1 : 0);
        }
    }

    [Fact]
    public async Task La_base_contrasta_presencias_y_exige_medidas_resueltas_antes_del_cierre()
    {
        await using var db = Contexto(_tce.Id, _usuario);
        var centro = _requisitos.CentroId!.Value;
        var zona = new ZonaTrabajoCentro(centro, "Muelle", _usuario, DateTime.UtcNow);
        db.Add(zona);
        await db.SaveChangesAsync();
        var hora = DateTime.UtcNow.AddMinutes(-1);
        hora = hora.AddTicks(-(hora.Ticks % 10));

        async Task Rechaza(string restriccion)
        {
            var error = await FluentActions.Awaiting(() => db.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
            error.Which.InnerException.Should().BeOfType<PostgresException>().Which.ConstraintName.Should().Be(restriccion);
            db.ChangeTracker.Clear();
        }

        SucesoPreventivoCentro Crear(Guid[] presentes) =>
            new(zona, TipoSucesoPreventivo.Paralizacion, hora, "Derrame", presentes, _usuario, DateTime.UtcNow);
        db.Add(Crear([Guid.NewGuid()]));
        await Rechaza("CK_SucesoPreventivoCentro_Presencias");
        var suceso = Crear([]);
        db.Add(suceso);
        await db.SaveChangesAsync();
        var original = suceso.Version;
        var editable = await db.Set<ZonaTrabajoCentro>().AsTracking().SingleAsync();
        editable.Retirar(_usuario, DateTime.UtcNow);
        await Rechaza("CK_ZonaTrabajoCentro_Vigencia");

        Task<SucesoPreventivoCentro> Leer() =>
            db.Set<SucesoPreventivoCentro>().AsTracking().Include(s => s.Medidas).SingleAsync();
        suceso = await Leer();
        var medida = suceso.AnadirMedida("Retirar material", _usuario, DateTime.UtcNow);
        db.Add(suceso.Medidas.Single());
        await db.SaveChangesAsync();
        suceso.Version.Should().NotBe(original);
        db.Entry(suceso).Property(s => s.CerradoEnUtc).CurrentValue = DateTime.UtcNow;
        db.Entry(suceso).Property(s => s.CerradoPorUsuarioId).CurrentValue = _usuario;
        await Rechaza("CK_SucesoPreventivoCentro_Vigencia");
        suceso = await Leer();
        suceso.ResolverMedida(medida, "Fecha errónea", _usuario, DateTime.UtcNow.AddDays(1));
        await Rechaza("CK_MedidaCorrectoraCentro_Vigencia");
        suceso = await Leer();
        suceso.ResolverMedida(medida, "Retirada verificada", _usuario, DateTime.UtcNow);
        await db.SaveChangesAsync();
        suceso.Cerrar(_usuario, DateTime.UtcNow.AddDays(1));
        await Rechaza("CK_SucesoPreventivoCentro_Vigencia");
        suceso = await Leer();
        suceso.Cerrar(_usuario, DateTime.UtcNow);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        (await Leer()).CerradoEnUtc.Should().NotBeNull();
        var detalles = await db.RegistrosAuditoria.Where(r => r.EntidadId == suceso.Id || r.EntidadId == medida)
            .Select(r => r.DatosDespues).ToListAsync();
        detalles.Should().NotBeEmpty();
        string.Join(" ", detalles).Should().NotContain("Derrame").And.NotContain("Retirar material").And.NotContain("Retirada verificada");
        await using var ajeno = Contexto(_otro.Id, _ajeno);
        (await ajeno.Set<SucesoPreventivoCentro>().IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        (await ajeno.Set<MedidaCorrectoraCentro>().IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
    }
}
