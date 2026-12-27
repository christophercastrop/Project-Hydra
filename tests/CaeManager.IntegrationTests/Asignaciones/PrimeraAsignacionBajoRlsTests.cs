using CaeManager.Application.Asignaciones;
using CaeManager.Application.Asignaciones.Commands.CrearAsignacion;
using CaeManager.Application.Asignaciones.Commands.CrearAsignaciones;
using CaeManager.Application.Asignaciones.Commands.DarDeBajaAsignacion;
using CaeManager.Application.Asignaciones.Commands.ReactivarAsignacion;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Acreditacion;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Trabajadores.Commands.CrearTrabajador;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Domain.Subcontratas;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Asignaciones;

public class PrimeraAsignacionBajoRlsTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly TenantActualAmbiental _actual = new();
    private readonly Guid _gestor = Guid.NewGuid();
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();
    private CaeManagerDbContext _runtime = null!;
    private AlcanceDatosService _alcance = null!;
    private AutoridadAsignacionesService _autoridad = null!;
    private SerializacionAltasAcreditacionEmpresa _serializacion = null!;
    private Guid _subcontrata;
    private Guid _centro;
    private Guid _otroCentro;
    private Guid _sinAsignacion;
    private Guid _conBaja;
    private Guid _baja;
    private Guid _conAltaEnOtroCentro;
    private Guid _deOtraSubcontrata;

    private CaeManagerDbContext CrearContextoDeSiembra()
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadena, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(_actual))
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), _actual);
    }

    public async Task InitializeAsync()
    {
        var tenant = new Tenant("Organización de prueba");
        _actual.TenantId = tenant.Id;
        await using var contexto = CrearContextoDeSiembra();
        await contexto.Database.MigrateAsync();
        contexto.Tenants.Add(tenant);
        await contexto.SaveChangesAsync();

        var propia = new Empresa("Montajes de prueba", "B66778895");
        var norte = Empresa.CrearComoCliente("Norte de prueba", "B12345674", false, null, null);
        var sur = Empresa.CrearComoCliente("Sur de prueba", "B87654323", false, null, null);
        var subcontrata = Empresa.CrearComoSubcontrata("Equipos de prueba", null, NivelServicioSubcontrata.Gestionada.ToString());
        var otra = Empresa.CrearComoSubcontrata("Taller de prueba", null, NivelServicioSubcontrata.Gestionada.ToString());
        contexto.Empresas.AddRange(propia, norte, sur, subcontrata, otra);
        await contexto.SaveChangesAsync();

        var desde = DateTime.UtcNow.AddDays(-1);
        contexto.RelacionesEmpresariales.AddRange(
            RelacionEmpresarial.Migrar(subcontrata.Id, norte.Id, desde, desde),
            RelacionEmpresarial.Migrar(subcontrata.Id, sur.Id, desde, desde),
            RelacionEmpresarial.Migrar(otra.Id, sur.Id, desde, desde));
        var centro = new Centro(norte.Id, propia.Id, "Centro norte");
        var otroCentro = new Centro(sur.Id, propia.Id, "Centro sur");
        contexto.Centros.AddRange(centro, otroCentro);
        var operacion = AsignacionOperacion.Interna(tenant.Id, ServicioCae.Outbound,
            AmbitoAsignacion.DeRelacionCliente(norte.Id), desde, null, desde);
        contexto.AsignacionesOperacion.Add(operacion);
        contexto.AsignacionesCartera.Add(AsignacionCartera.Interna(
            operacion, _gestor, AmbitoAsignacion.Universal, desde, null, desde));

        var nuevo = Trabajador.DeSubcontrata(subcontrata.Id, "Ana", "Prueba", "00000001R");
        var anterior = Trabajador.DeSubcontrata(subcontrata.Id, "Luis", "Prueba", "00000002W");
        var activo = Trabajador.DeSubcontrata(subcontrata.Id, "Elena", "Prueba", "00000003A");
        var deOtra = Trabajador.DeSubcontrata(otra.Id, "Juan", "Prueba", "00000004G");
        contexto.Trabajadores.AddRange(nuevo, anterior, activo, deOtra);
        await contexto.SaveChangesAsync();
        var baja = new Asignacion(anterior.Id, centro.Id, _hoy.AddDays(-3));
        baja.DarDeBaja(_hoy.AddDays(-1));
        contexto.Asignaciones.AddRange(baja, new Asignacion(activo.Id, otroCentro.Id, _hoy));
        await contexto.SaveChangesAsync();

        (_subcontrata, _centro, _otroCentro) = (subcontrata.Id, centro.Id, otroCentro.Id);
        (_sinAsignacion, _conBaja, _baja) = (nuevo.Id, anterior.Id, baja.Id);
        (_conAltaEnOtroCentro, _deOtraSubcontrata) = (activo.Id, deOtra.Id);
        var usuario = new CurrentUserServiceFalso(_gestor, Roles.GestorCae, tenantOrigenId: tenant.Id);
        var opcionesRuntime = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena))
            .AddInterceptors(new AuditoriaInterceptor(new ActorFijo(_gestor)), new TenantSelladoInterceptor(_actual),
                new TenantRlsConnectionInterceptor(_actual, new SinClienteActivo(), usuario, BaseDatosPostgresDePruebas.FirmanteContextoRls))
            .Options;
        _runtime = new CaeManagerDbContext(opcionesRuntime, new EphemeralDataProtectionProvider(), _actual);
        var sesion = new SesionPrivilegiadaAusente();
        _alcance = new AlcanceDatosService(_runtime, usuario, _actual, sesion);
        _autoridad = new AutoridadAsignacionesService(_runtime, usuario, _alcance, sesion);
        _serializacion = new SerializacionAltasAcreditacionEmpresa(_runtime, new TransaccionDeComando(_runtime), _actual);
    }

    public async Task DisposeAsync()
    {
        await _runtime.DisposeAsync();
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadena);
    }

    [Fact]
    public async Task El_gestor_CAE_ve_al_trabajador_de_la_subcontrata_desde_su_primera_alta_en_un_centro_de_su_cartera()
    {
        var crear = new CrearTrabajadorCommandHandler(new TrabajadorRepository(_runtime), _runtime,
            new CatalogoTrabajadoresEmpresaRepository(_runtime), _alcance, _runtime);
        var alta = await crear.Handle(new CrearTrabajadorCommand(
            null, _subcontrata, "Laura", "Prueba", "00000005M", null, null, null), CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        _alcance.Invalidar();
        (await _alcance.ObtenerTrabajadorIdsVisiblesAsync()).Should().BeEmpty();

        var asignar = new CrearAsignacionCommandHandler(new AsignacionRepository(_runtime), _autoridad,
            AltaAcreditacionesDePrueba.Con(_runtime), _runtime, _serializacion, _alcance);
        var fuera = await asignar.Handle(new CrearAsignacionCommand(alta.Valor, _otroCentro, _hoy), CancellationToken.None);
        fuera.EsFallido.Should().BeTrue();

        var dentro = await asignar.Handle(new CrearAsignacionCommand(alta.Valor, _centro, _hoy), CancellationToken.None);
        dentro.EsExitoso.Should().BeTrue();
        _alcance.Invalidar();
        (await _alcance.ObtenerTrabajadorIdsVisiblesAsync()).Should().Equal(alta.Valor);
        (await _runtime.Asignaciones.SingleAsync(a => a.TrabajadorId == alta.Valor)).CentroId.Should().Be(_centro);
    }

    [Fact]
    public async Task El_lote_admite_altas_nuevas_de_la_subcontrata_gestionada_sin_asignaciones_activas_y_conserva_las_bajas()
    {
        var reapertura = await Deshacer(_gestor).Handle(new ReactivarAsignacionCommand(_baja), CancellationToken.None);
        reapertura.Error.Codigo.Should().Be("Asignacion.PlazoDeshacerCerrado");

        var resultado = await Lote(_serializacion).Handle(new CrearAsignacionesCommand(
            [_sinAsignacion, _conBaja, _conAltaEnOtroCentro, _deOtraSubcontrata], [_centro, _otroCentro], _hoy), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Creadas.Should().Be(2);
        resultado.Valor.Errores.Should().Equal("Se han omitido 2 trabajadores de la selección.", "Se ha omitido 1 centro de la selección.");
        (await _runtime.Asignaciones.Where(a => a.CentroId == _centro && a.FechaBaja == null)
            .Select(a => a.TrabajadorId).ToListAsync()).Should().BeEquivalentTo(new[] { _sinAsignacion, _conBaja });
        (await _runtime.Asignaciones.Where(a => a.CentroId == _otroCentro)
            .Select(a => a.TrabajadorId).ToListAsync()).Should().Equal(_conAltaEnOtroCentro);
        (await _runtime.Asignaciones.Where(a => a.Id == _baja).Select(a => a.FechaBaja).SingleAsync()).Should().Be(_hoy.AddDays(-1));
    }

    [Fact]
    public async Task El_lote_comprueba_las_altas_confirmadas_mientras_esperaba_el_candado()
    {
        var serializacion = new AntesDelCandado(_serializacion, async () =>
        {
            await using var otroContexto = CrearContextoDeSiembra();
            otroContexto.Asignaciones.Add(new Asignacion(_sinAsignacion, _otroCentro, _hoy));
            await otroContexto.SaveChangesAsync();
        });
        var resultado = await Lote(serializacion).Handle(new CrearAsignacionesCommand(
            [_sinAsignacion, _conBaja], [_centro], _hoy), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Creadas.Should().Be(1);
        (await _runtime.Asignaciones.Where(a => a.CentroId == _centro && a.FechaBaja == null)
            .Select(a => a.TrabajadorId).ToListAsync()).Should().Equal(_conBaja);
        (await _runtime.Asignaciones.Where(a => a.TrabajadorId == _sinAsignacion)
            .Select(a => a.CentroId).ToListAsync()).Should().Equal(_otroCentro);
    }

    [Theory]
    [InlineData(Roles.GestorCae, 2)]
    [InlineData(Roles.CoordinadorCae, 0)]
    [InlineData(Roles.Consulta, 0)]
    [InlineData(Roles.Cliente, 0)]
    [InlineData(Roles.ControlAcceso, 0)]
    public async Task Solo_el_gestor_CAE_obtiene_la_primera_alta_y_nunca_sobre_trabajadores_ajenos(string rol, int admitidos)
    {
        var usuario = new CurrentUserServiceFalso(_gestor, rol, tenantOrigenId: _actual.TenantId);
        var sesion = new SesionPrivilegiadaAusente();
        var autoridad = new AutoridadAsignacionesService(
            _runtime, usuario, new AlcanceDatosService(_runtime, usuario, _actual, sesion), sesion);
        Guid[] todos = [_sinAsignacion, _conBaja, _conAltaEnOtroCentro, _deOtraSubcontrata, Guid.NewGuid()];

        (await autoridad.FiltrarTrabajadoresParaAltaAsync(todos)).Should()
            .BeEquivalentTo(admitidos == 0 ? Array.Empty<Guid>() : new[] { _sinAsignacion, _conBaja });
        (await autoridad.FiltrarTrabajadoresConAutoridadAsync(todos)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(0, true)]
    public async Task Una_baja_ocupa_al_trabajador_hasta_su_fecha(int diasHastaLaBaja, bool admitido)
    {
        await using (var siembra = CrearContextoDeSiembra())
        {
            var asignacion = await siembra.Asignaciones.SingleAsync(a => a.TrabajadorId == _conAltaEnOtroCentro);
            asignacion.DarDeBaja(_hoy.AddDays(diasHastaLaBaja));
            await siembra.SaveChangesAsync();
        }

        (await _autoridad.FiltrarTrabajadoresParaAltaAsync([_conAltaEnOtroCentro]))
            .Contains(_conAltaEnOtroCentro).Should().Be(admitido);
    }

    [Fact]
    public async Task Una_asignacion_futura_que_se_cierra_el_dia_de_su_alta_no_ocupa_al_trabajador()
    {
        await using (var siembra = CrearContextoDeSiembra())
        {
            var anulada = new Asignacion(_sinAsignacion, _otroCentro, _hoy.AddDays(30));
            anulada.DarDeBaja(_hoy.AddDays(30));
            siembra.Asignaciones.Add(anulada);
            await siembra.SaveChangesAsync();
        }

        (await _autoridad.FiltrarTrabajadoresParaAltaAsync([_sinAsignacion])).Should().Equal(_sinAsignacion);
    }

    [Fact]
    public async Task Sin_relacion_empresarial_vigente_la_subcontrata_no_da_primera_alta()
    {
        await using (var siembra = CrearContextoDeSiembra())
        {
            foreach (var relacion in await siembra.RelacionesEmpresariales.Where(r => r.ProveedoraId == _subcontrata).ToListAsync())
                relacion.Cerrar(DateTime.UtcNow);
            await siembra.SaveChangesAsync();
        }

        (await _autoridad.FiltrarTrabajadoresParaAltaAsync([_sinAsignacion])).Should().BeEmpty();
    }

    [Fact]
    public async Task Un_trabajador_en_la_papelera_no_obtiene_la_primera_alta()
    {
        await using (var siembra = CrearContextoDeSiembra())
        {
            (await siembra.Trabajadores.SingleAsync(t => t.Id == _sinAsignacion)).MarcarComoEliminado(_gestor);
            await siembra.SaveChangesAsync();
        }

        (await _autoridad.FiltrarTrabajadoresParaAltaAsync([_sinAsignacion])).Should().BeEmpty();
    }

    [Fact]
    public async Task Un_trabajador_de_otro_tenant_no_obtiene_la_primera_alta()
    {
        var propio = _actual.TenantId;
        var otroTenant = new Tenant("Otra organización de prueba");
        Guid ajenoId;
        _actual.TenantId = otroTenant.Id;
        try
        {
            await using var siembra = CrearContextoDeSiembra();
            siembra.Tenants.Add(otroTenant);
            var subcontrata = Empresa.CrearComoSubcontrata("Equipos ajenos", null, NivelServicioSubcontrata.Gestionada.ToString());
            siembra.Empresas.Add(subcontrata);
            await siembra.SaveChangesAsync();
            var ajeno = Trabajador.DeSubcontrata(subcontrata.Id, "Marta", "Prueba", "00000006Y");
            siembra.Trabajadores.Add(ajeno);
            await siembra.SaveChangesAsync();
            ajenoId = ajeno.Id;
        }
        finally
        {
            _actual.TenantId = propio;
        }

        (await _autoridad.FiltrarTrabajadoresParaAltaAsync([ajenoId, _sinAsignacion])).Should().Equal(_sinAsignacion);
    }

    /// <summary>
    /// La baja de su única Asignación saca al Trabajador de la cartera acotada; quien la dio la deshace en el plazo, con el
    /// autor y el instante leídos de la auditoría que dejó la propia baja. Ni otra persona ni pasado el plazo.
    /// </summary>
    [Fact]
    public async Task Quien_da_la_baja_la_deshace_en_ocho_segundos_y_nadie_mas()
    {
        var asignar = new CrearAsignacionCommandHandler(new AsignacionRepository(_runtime), _autoridad,
            AltaAcreditacionesDePrueba.Con(_runtime), _runtime, _serializacion, _alcance);
        var alta = await asignar.Handle(new CrearAsignacionCommand(_sinAsignacion, _centro, _hoy), CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        _alcance.Invalidar();
        (await new DarDeBajaAsignacionCommandHandler(new AsignacionRepository(_runtime), _autoridad, _runtime)
            .Handle(new DarDeBajaAsignacionCommand(alta.Valor, _hoy), CancellationToken.None)).EsExitoso.Should().BeTrue();
        _alcance.Invalidar();
        (await _alcance.ObtenerTrabajadorIdsVisiblesAsync()).Should().BeEmpty();
        var baja = DateTime.SpecifyKind(await _runtime.RegistrosAuditoria
            .Where(r => r.EntidadId == alta.Valor).MaxAsync(r => r.FechaUtc), DateTimeKind.Utc);
        var orden = new ReactivarAsignacionCommand(alta.Valor);

        (await Deshacer(Guid.NewGuid(), baja.AddSeconds(1)).Handle(orden, CancellationToken.None))
            .Error.Codigo.Should().Be("Asignacion.PlazoDeshacerCerrado");
        (await Deshacer(_gestor, baja.AddSeconds(9)).Handle(orden, CancellationToken.None))
            .Error.Codigo.Should().Be("Asignacion.PlazoDeshacerCerrado");
        (await Deshacer(_gestor, baja.AddSeconds(7)).Handle(orden, CancellationToken.None)).EsExitoso.Should().BeTrue();

        (await _runtime.Asignaciones.Where(a => a.TrabajadorId == _sinAsignacion && a.FechaBaja == null)
            .Select(a => a.Id).ToListAsync()).Should().Equal(alta.Valor);
    }

    private ReactivarAsignacionCommandHandler Deshacer(Guid usuario, DateTime? ahoraUtc = null) =>
        new(new AsignacionRepository(_runtime), _autoridad, AltaAcreditacionesDePrueba.Con(_runtime), _runtime, _serializacion,
            new PlazoParaDeshacerBajaService(_runtime, new ActorFijo(usuario), new TrabajadorRepository(_runtime)),
            new RelojFijo(ahoraUtc ?? DateTime.UtcNow), _alcance);

    private sealed class RelojFijo(DateTime ahoraUtc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(ahoraUtc, TimeSpan.Zero);
    }

    private sealed class ActorFijo(Guid usuario) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(ActorAuditoria.Normal(usuario));

        public ActorAuditoria? ObtenerSiYaEstaResuelto() => ActorAuditoria.Normal(usuario);
    }

    private CrearAsignacionesCommandHandler Lote(ISerializacionAltasAcreditacionEmpresa serializacion) =>
        new(new AsignacionRepository(_runtime), _runtime, _autoridad, AltaAcreditacionesDePrueba.Con(_runtime),
            _runtime, serializacion, _alcance);

    private sealed class AntesDelCandado(ISerializacionAltasAcreditacionEmpresa serializacion, Func<Task> antes)
        : ISerializacionAltasAcreditacionEmpresa
    {
        public async Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            await antes();
            return await serializacion.EjecutarAsync(operacion, cancellationToken);
        }
    }

    private sealed class SinClienteActivo : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
