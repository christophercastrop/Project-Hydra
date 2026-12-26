using CaeManager.Application.Asignaciones;
using CaeManager.Application.Auditoria;
using CaeManager.Application.Common;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Trabajadores;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;

namespace CaeManager.Application.Tests.Asignaciones;

/// <summary>Una baja la deshace solo quien la dio y en los ocho segundos siguientes; todo sale de su fila de auditoría.</summary>
public class PlazoParaDeshacerBajaServiceTests
{
    private const string Baja = """{"FechaBaja":"2026-09-25"}""";
    private const string Reapertura = """{"FechaBaja":null}""";

    private readonly Guid _autor = Guid.NewGuid();
    private readonly TrabajadorRepositorioFalso _trabajadores = new();
    private readonly AuditoriaFalsa _auditoria = new();
    private readonly Asignacion _asignacion;

    public PlazoParaDeshacerBajaServiceTests()
    {
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Laura", "Prueba", "00000005M");
        _trabajadores.Trabajadores.Add(trabajador);
        _asignacion = new Asignacion(trabajador.Id, Guid.NewGuid(), new DateOnly(2026, 7, 2));
        _asignacion.DarDeBaja(new DateOnly(2026, 9, 25));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(8, true)]
    [InlineData(8.001, false)]
    [InlineData(-0.001, false)]
    public async Task El_plazo_dura_ocho_segundos_desde_la_baja(double segundos, bool abierto)
    {
        var baja = Registrar(Baja, _autor);

        (await EstaAbierto(ActorAuditoria.Normal(_autor), baja.AddSeconds(segundos))).Should().Be(abierto);
    }

    [Fact]
    public async Task Otra_persona_no_la_deshace()
    {
        var baja = Registrar(Baja, _autor);

        (await EstaAbierto(ActorAuditoria.Normal(Guid.NewGuid()), baja)).Should().BeFalse();
    }

    [Fact]
    public async Task Sin_persona_identificada_no_se_deshace_aunque_la_baja_tampoco_la_tenga()
    {
        var baja = Registrar(Baja, null);

        (await EstaAbierto(ActorAuditoria.SinResolver, baja)).Should().BeFalse();
    }

    /// <summary>Una integración lleva identidad resuelta, pero no es una persona.</summary>
    [Fact]
    public async Task Una_integracion_no_deshace_aunque_su_identidad_coincida()
    {
        var baja = Registrar(Baja, _autor);

        using (AmbitoActorAuditoria.EstablecerIntegracionExterna())
            (await EstaAbierto(ActorAuditoria.Normal(_autor), baja)).Should().BeFalse();

        (await EstaAbierto(ActorAuditoria.Normal(_autor), baja)).Should().BeTrue();
    }

    [Fact]
    public async Task Con_identidad_simulada_cuentan_las_dos_personas()
    {
        var real = Guid.NewGuid();
        var baja = Registrar(Baja, _autor, real);

        (await EstaAbierto(Simulado(real, _autor), baja)).Should().BeTrue();
        (await EstaAbierto(ActorAuditoria.Normal(real), baja)).Should().BeFalse();
        (await EstaAbierto(ActorAuditoria.Normal(_autor), baja)).Should().BeFalse();
        (await EstaAbierto(Simulado(real, Guid.NewGuid()), baja)).Should().BeFalse();
    }

    [Fact]
    public async Task Si_otra_persona_la_volvio_a_dar_de_baja_manda_la_ultima()
    {
        Registrar(Baja, _autor);
        Registrar(Reapertura, _autor);
        var otra = Guid.NewGuid();
        var ultima = Registrar(Baja, otra);

        (await EstaAbierto(ActorAuditoria.Normal(_autor), ultima)).Should().BeFalse();
        (await EstaAbierto(ActorAuditoria.Normal(otra), ultima)).Should().BeTrue();
    }

    [Fact]
    public async Task La_baja_de_otra_asignacion_no_cuenta()
    {
        var baja = Registrar(Baja, _autor, asignacionId: Guid.NewGuid());

        (await EstaAbierto(ActorAuditoria.Normal(_autor), baja)).Should().BeFalse();
    }

    [Fact]
    public async Task Un_cambio_posterior_que_no_toca_la_baja_no_la_tapa()
    {
        Registrar(Baja, _autor);
        var despues = Registrar("""{"FechaAlta":"2026-07-01"}""", Guid.NewGuid());

        (await EstaAbierto(ActorAuditoria.Normal(_autor), despues)).Should().BeTrue();
    }

    [Fact]
    public async Task Si_el_trabajador_ya_no_esta_no_se_deshace()
    {
        var baja = Registrar(Baja, _autor);
        _trabajadores.Trabajadores.Clear();

        (await EstaAbierto(ActorAuditoria.Normal(_autor), baja)).Should().BeFalse();
    }

    private static ActorAuditoria Simulado(Guid real, Guid simulado) =>
        new(real, simulado, TipoViaAcceso.SesionPrivilegiada, Guid.NewGuid());

    private Task<bool> EstaAbierto(ActorAuditoria actor, DateTime pedidoUtc) =>
        new PlazoParaDeshacerBajaService(_auditoria, new ActorAuditoriaFijoFalso(actor), _trabajadores)
            .EstaAbiertoAsync(_asignacion, pedidoUtc);

    /// <summary>Una fila más, siempre posterior a las anteriores. Devuelve su instante.</summary>
    private DateTime Registrar(string datosDespues, Guid? usuario, Guid? real = null, Guid? asignacionId = null)
    {
        var registro = new RegistroAuditoria(nameof(Asignacion), asignacionId ?? _asignacion.Id, "Modificado",
            datosAntes: null, datosDespues, usuarioId: usuario, tipoActor: TipoActorAuditoria.Persona,
            actorRealUsuarioId: real ?? usuario);
        while (_auditoria.Filas.Count > 0 && registro.FechaUtc <= _auditoria.Filas[^1].FechaUtc)
            registro = new RegistroAuditoria(registro.EntidadTipo, registro.EntidadId, registro.Accion,
                registro.DatosAntes, registro.DatosDespues, registro.UsuarioId, registro.TipoActor, registro.ActorRealUsuarioId);
        _auditoria.Filas.Add(registro);
        return registro.FechaUtc;
    }

    private sealed class AuditoriaFalsa : IAuditoriaQueryContext
    {
        public List<RegistroAuditoria> Filas { get; } = [];
        public IQueryable<RegistroAuditoria> RegistrosAuditoria => new TestAsyncQueryable<RegistroAuditoria>(Filas.AsQueryable());
        public IQueryable<RegistroAccesoDocumentoSensible> RegistrosAccesoDocumentoSensible => throw new NotSupportedException();
    }
}
