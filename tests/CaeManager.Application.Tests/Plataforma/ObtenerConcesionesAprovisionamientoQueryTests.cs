using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Plataforma.Queries.ObtenerConcesionesAprovisionamiento;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Plataforma;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Plataforma;

public class ObtenerConcesionesAprovisionamientoQueryTests
{
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly Guid _origen = Guid.NewGuid();
    private readonly Guid _objetivo = Guid.NewGuid();

    [Fact]
    public async Task Solo_devuelve_los_objetivos_ajenos_cubiertos_por_concesiones_propias_vigentes_de_aprovisionamiento()
    {
        var ahora = DateTime.UtcNow;
        var otro = Guid.NewGuid();
        var propia = ConcesionPrivilegio.SobreTenants(_usuario, CapacidadPrivilegio.Aprovisionamiento,
            [_objetivo, otro, _origen], ahora.AddDays(-1), ahora.AddDays(1));
        var ajena = ConcesionPrivilegio.SobreTenants(Guid.NewGuid(), CapacidadPrivilegio.Aprovisionamiento,
            [_objetivo], ahora.AddDays(-1), ahora.AddDays(1), concedidaPorUsuarioId: _usuario);
        var caducada = ConcesionPrivilegio.SobreTenants(_usuario, CapacidadPrivilegio.Aprovisionamiento,
            [_objetivo], ahora.AddDays(-2), ahora.AddDays(-1));
        var futura = ConcesionPrivilegio.SobreTenants(_usuario, CapacidadPrivilegio.Aprovisionamiento,
            [_objetivo], ahora.AddDays(1), ahora.AddDays(2));
        var revocada = ConcesionPrivilegio.SobreTenants(_usuario, CapacidadPrivilegio.Aprovisionamiento,
            [_objetivo], ahora.AddDays(-1), ahora.AddDays(1));
        // El fin sigue en el futuro para aislar la comprobación del estado.
        revocada.Revocar(ahora.AddHours(1));
        var lectura = ConcesionPrivilegio.SobreTenants(_usuario, CapacidadPrivilegio.SoporteLectura,
            [_objetivo], ahora.AddDays(-1), ahora.AddDays(1));
        var contexto = new Contexto([propia, ajena, caducada, futura, revocada, lectura], _objetivo);

        var resultado = await ConsultarAsync(contexto, ActorAuditoria.Normal(_usuario));

        resultado.Should().Equal(
            new ConcesionAprovisionamientoDto(propia.Id, _objetivo, "Delta", propia.VigenciaHasta),
            new ConcesionAprovisionamientoDto(propia.Id, otro, "Norte", propia.VigenciaHasta));
    }

    [Fact]
    public async Task Sin_concesiones_devuelve_una_lista_vacia()
    {
        var resultado = await ConsultarAsync(new Contexto([], _objetivo), ActorAuditoria.Normal(_usuario));

        resultado.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public async Task Sin_actor_real_o_si_no_coincide_con_la_cuenta_no_consulta_el_catalogo()
    {
        (await ConsultarAsync(new Contexto(), ActorAuditoria.Normal(null))).Should().BeNull();
        (await ConsultarAsync(new Contexto(), ActorAuditoria.Normal(Guid.NewGuid()))).Should().BeNull();
    }

    [Fact]
    public async Task Con_actor_real_vacio_aunque_coincida_con_la_cuenta_no_consulta_el_catalogo()
    {
        var cuenta = new CurrentUserServiceFalso(Guid.Empty, tenantOrigenId: _origen);

        (await ConsultarAsync(new Contexto(), ActorAuditoria.Normal(Guid.Empty), usuario: cuenta)).Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_tenant_de_origen_nulo_o_vacio_no_consulta_el_catalogo(bool nulo)
    {
        var cuenta = new CurrentUserServiceFalso(_usuario, tenantOrigenId: nulo ? null : Guid.Empty);

        (await ConsultarAsync(new Contexto(), ActorAuditoria.Normal(_usuario), usuario: cuenta)).Should().BeNull();
    }

    [Fact]
    public async Task Con_impersonacion_operacion_delegada_o_sesion_privilegiada_no_consulta_el_catalogo()
    {
        var normal = ActorAuditoria.Normal(_usuario);
        (await ConsultarAsync(new Contexto(), normal with { UsuarioSimuladoId = Guid.NewGuid() })).Should().BeNull();
        (await ConsultarAsync(new Contexto(), normal with { Via = TipoViaAcceso.OperacionDelegada })).Should().BeNull();
        (await ConsultarAsync(new Contexto(), normal with { Via = TipoViaAcceso.SesionPrivilegiada })).Should().BeNull();
        (await ConsultarAsync(new Contexto(), normal, new ConSesionActiva())).Should().BeNull();
    }

    private Task<IReadOnlyList<ConcesionAprovisionamientoDto>?> ConsultarAsync(
        Contexto contexto, ActorAuditoria actor, ISesionPrivilegiadaActual? sesion = null,
        ICurrentUserService? usuario = null) =>
        new ObtenerConcesionesAprovisionamientoQueryHandler(contexto, new ActorFijo(actor),
            usuario ?? new CurrentUserServiceFalso(_usuario, tenantOrigenId: _origen), sesion ?? new SesionPrivilegiadaAusente())
            .Handle(new ObtenerConcesionesAprovisionamientoQuery(), CancellationToken.None);

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class ConSesionActiva : ISesionPrivilegiadaActual
    {
        private readonly SesionPrivilegiadaActiva _sesion = new(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), CapacidadPrivilegio.SoporteLectura, null);

        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(_sesion);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            ObtenerAsync(cancellationToken);
    }

    private sealed class Contexto(ConcesionPrivilegio[]? datos = null, Guid delta = default)
        : IConcesionesAprovisionamientoQueryContext
    {
        private ConcesionPrivilegio[] Filas => datos ?? throw new InvalidOperationException("No se debe consultar.");

        public IQueryable<ConcesionPrivilegio> ConcesionesPrivilegio =>
            new TestAsyncQueryable<ConcesionPrivilegio>(Filas.AsQueryable());

        public IQueryable<ObjetivoDeConcesion> ObjetivosDeConcesion =>
            Filas.SelectMany(c => c.TenantsAlcanzados.Select(t => new ObjetivoDeConcesion
            {
                ConcesionId = c.Id,
                TenantObjetivoId = t.TenantId,
                Nombre = t.TenantId == delta ? "Delta" : "Norte"
            })).AsQueryable();

        public IQueryable<EstadoBootstrapPlataforma> EstadoBootstrapPlataforma => throw new NotSupportedException();
        public IQueryable<SesionPrivilegiada> SesionesPrivilegiadas => throw new NotSupportedException();
        public IQueryable<TenantAlcanzadoPorConcesion> TenantsAlcanzadosPorConcesion => throw new NotSupportedException();
    }
}
