using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Commands.AbrirAccesoSoporte;
using CaeManager.Application.Tenants.Commands.CerrarAccesoSoporte;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Soporte;
using CaeManager.Domain.Tenants;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Tenants;

/// <summary>
/// La ventana de Soporte TALVEG es de una sola persona: abrirla y cerrarla retiran todas las filas vivas de esa
/// delegación, y nadie abre la suya mientras otra persona tenga la ventana vigente. La espera real del bloqueo y la
/// RLS las mide <c>VentanaDeSoporteDeUnaSolaPersonaBajoRuntimeTests</c>.
/// </summary>
public class VentanaDeSoporteDeUnaSolaPersonaTests
{
    private readonly Guid _personaA = Guid.NewGuid();
    private readonly Guid _personaB = Guid.NewGuid();
    private readonly Guid _tenantPropietario = Guid.NewGuid();
    private readonly Tenant _plataforma = new("TALVEG");
    private readonly DelegacionTenant _soporte;
    private readonly DelegacionTenantRepositorioFalso _delegaciones = new();
    private readonly AsignacionOperadorDelegadoRepositorioFalso _asignaciones = new();
    private readonly TenantsQueryContextFalso _tenants = new();
    private readonly RegistroActividadFalso _registro = new();
    private readonly UnitOfWorkFalso _unidad = new();
    private readonly TransaccionConAmbito _transaccion = new();
    private Action? _mientrasEsperaElBloqueo;
    private readonly List<bool> _bloqueosDentroDeLaTransaccion = [];

    public VentanaDeSoporteDeUnaSolaPersonaTests()
    {
        _plataforma.MarcarComoPlataforma();
        _tenants.ListaTenants.Add(_plataforma);
        _soporte = DelegacionTenant.ParaSoporte(_plataforma.Id, _tenantPropietario);
        _delegaciones.Delegaciones.Add(_soporte);
    }

    [Fact]
    public async Task Abrir_tras_caducar_la_ventana_de_otra_persona_deja_solo_la_fila_de_quien_abre()
    {
        VentanaCaducadaDe(_personaA);

        var resultado = await AbrirAsync(_personaB);

        resultado.EsExitoso.Should().BeTrue();
        _soporte.EstaVigente(DateTime.UtcNow).Should().BeTrue();
        _asignaciones.Asignaciones.Select(a => a.UsuarioId).Should().Equal([_personaB],
            "la ventana nueva es solo de quien la abre");
    }

    [Fact]
    public async Task Cerrar_retira_las_filas_de_todas_las_personas()
    {
        VentanaVigenteDe(_personaB);
        _asignaciones.Agregar(new AsignacionOperadorDelegado(_soporte.Id, _personaA, "Consulta"));

        var resultado = await CerrarAsync(_personaB);

        resultado.EsExitoso.Should().BeTrue();
        _soporte.Activa.Should().BeFalse();
        _asignaciones.Asignaciones.Should().BeEmpty("ninguna fila sobrevive al cierre de la ventana");
        _registro.Registros.Should().ContainSingle().Which.Tipo.Should().Be(TipoActividadSoporte.AccesoRevocado);
        _unidad.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Con_la_ventana_de_otra_persona_vigente_no_se_abre_y_la_suya_sigue_igual()
    {
        VentanaVigenteDe(_personaA);
        var caducidad = _soporte.ExpiraEnUtc;

        var resultado = await AbrirAsync(_personaB);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Soporte.VentanaDeOtraPersona");
        resultado.Error.Mensaje.Should().Be(
            "Otra persona de Soporte TALVEG tiene abierto el acceso a esta organización. " +
            "Podrás abrir el tuyo cuando lo cierre o cuando caduque.");
        _soporte.EstaVigente(DateTime.UtcNow).Should().BeTrue();
        _soporte.ExpiraEnUtc.Should().Be(caducidad);
        _asignaciones.Asignaciones.Should().ContainSingle().Which.UsuarioId.Should().Be(_personaA);
        _registro.Registros.Should().BeEmpty();
        _unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Una_fila_propia_anterior_a_la_ventana_vigente_no_la_hace_propia()
    {
        var filaDeB = new AsignacionOperadorDelegado(_soporte.Id, _personaB, "Consulta");
        _asignaciones.Agregar(filaDeB);
        _soporte.ActivarParaSoporte(
            "Incidencia de prueba", filaDeB.CreadoEnUtc.AddHours(2), filaDeB.CreadoEnUtc.AddTicks(1));
        _asignaciones.Agregar(new AsignacionOperadorDelegado(_soporte.Id, _personaA, "Consulta"));

        var resultado = await AbrirAsync(_personaB);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Soporte.VentanaDeOtraPersona", "la ventana vigente la abrió A, después de esa fila");
        _unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task La_misma_persona_no_prorroga_su_ventana_vigente_y_la_reabre_cuando_caduca()
    {
        VentanaVigenteDe(_personaA);
        (await AbrirAsync(_personaA)).Error.Codigo.Should().Be("DelegacionTenant.YaVigente");

        _soporte.Desactivar();
        VentanaCaducadaDe(_personaA);
        (await AbrirAsync(_personaA)).EsExitoso.Should().BeTrue();

        _asignaciones.Asignaciones.Should().ContainSingle().Which.UsuarioId.Should().Be(_personaA);
    }

    [Fact]
    public async Task La_apertura_decide_con_lo_que_otra_persona_confirmo_mientras_se_esperaba_el_bloqueo()
    {
        _mientrasEsperaElBloqueo = () => VentanaVigenteDe(_personaA);

        var resultado = await AbrirAsync(_personaB);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Soporte.VentanaDeOtraPersona");
        _asignaciones.Asignaciones.Should().ContainSingle().Which.UsuarioId.Should().Be(_personaA);
        _unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task El_cierre_retira_tambien_la_fila_confirmada_mientras_esperaba_el_bloqueo()
    {
        _mientrasEsperaElBloqueo = () => VentanaVigenteDe(_personaA);

        (await CerrarAsync(_personaB)).EsExitoso.Should().BeTrue();

        _soporte.Activa.Should().BeFalse();
        _asignaciones.Asignaciones.Should().BeEmpty();
    }

    [Fact]
    public async Task Abrir_y_cerrar_bloquean_la_delegacion_dentro_de_la_transaccion_en_el_ambito_del_Tenant_propietario()
    {
        await AbrirAsync(_personaA);
        await CerrarAsync(_personaA);

        _bloqueosDentroDeLaTransaccion.Should().Equal(true, true);
        _transaccion.Ambitos.Should().Equal(_tenantPropietario, _tenantPropietario);
    }

    [Fact]
    public async Task Las_filas_de_una_delegacion_de_Operador_CAE_externo_no_cambian()
    {
        var externa = new DelegacionTenant(_plataforma.Id, _tenantPropietario);
        _delegaciones.Delegaciones.Add(externa);
        AsignacionOperadorDelegado[] filas =
            [new(externa.Id, _personaA, "GestorCae"), new(externa.Id, _personaB, "CoordinadorCae")];
        _asignaciones.Asignaciones.AddRange(filas);

        (await AbrirAsync(_personaB)).EsExitoso.Should().BeTrue();
        (await CerrarAsync(_personaB)).EsExitoso.Should().BeTrue();
        (await AbrirAsync(_personaB, externa.Id)).Error.Codigo.Should().Be("DelegacionTenant.NoEncontrada");
        (await CerrarAsync(_personaB, externa.Id)).Error.Codigo.Should().Be("DelegacionTenant.NoEncontrada");

        _asignaciones.Asignaciones.Should().Equal(filas);
        externa.Activa.Should().BeTrue();
    }

    [Fact]
    public async Task Cerrar_dos_veces_registra_una_sola_revocacion()
    {
        VentanaVigenteDe(_personaA);

        (await CerrarAsync(_personaA)).EsExitoso.Should().BeTrue();
        (await CerrarAsync(_personaB)).EsExitoso.Should().BeTrue("el acceso ya está cerrado, que es lo que pedía");

        _registro.Registros.Should().ContainSingle().Which.UsuarioSoporteId.Should().Be(_personaA);
        _soporte.Revocaciones.Should().Be(1);
        _unidad.VecesGuardado.Should().Be(1, "el segundo cierre no tiene nada que guardar");
    }

    [Fact]
    public async Task Cerrar_un_acceso_ya_cerrado_retira_las_filas_que_queden_sin_registrar_otra_revocacion()
    {
        VentanaVigenteDe(_personaA);
        _soporte.Desactivar();

        (await CerrarAsync(_personaA)).EsExitoso.Should().BeTrue();

        _asignaciones.Asignaciones.Should().BeEmpty();
        _unidad.VecesGuardado.Should().Be(1);
        _registro.Registros.Should().BeEmpty("no había ningún acceso que cortar");
        _soporte.Revocaciones.Should().Be(1);
    }

    [Fact]
    public async Task Abrir_y_cerrar_recuperan_la_confirmacion_y_si_queda_incierta_lo_dicen()
    {
        (await AbrirAsync(_personaA)).EsExitoso.Should().BeTrue();
        (await CerrarAsync(_personaA)).EsExitoso.Should().BeTrue();
        _transaccion.ConRecuperacion.Should().Be(2);

        _transaccion.Incierta = true;
        foreach (var resultado in new[] { await AbrirAsync(_personaA), await CerrarAsync(_personaA) })
            resultado.Error.Codigo.Should().Be("Soporte.ConfirmacionIncierta");
    }

    [Fact]
    public void En_una_delegacion_de_Soporte_solo_rige_la_fila_nacida_con_la_ultima_ventana()
    {
        var externa = new DelegacionTenant(_plataforma.Id, _tenantPropietario);
        var filaExterna = new AsignacionOperadorDelegado(externa.Id, _personaA, "GestorCae");
        var anterior = new AsignacionOperadorDelegado(_soporte.Id, _personaA, "GestorCae");
        _tenants.ListaDelegacionesTenant.AddRange([_soporte, externa]);
        _tenants.ListaAsignacionesOperadorDelegado.AddRange([filaExterna, anterior]);

        QueRigen().Should().Equal([filaExterna.Id], "sin apertura registrada no rige ninguna fila de Soporte TALVEG");

        var ahora = anterior.CreadoEnUtc.AddTicks(1);
        _soporte.ActivarParaSoporte("Incidencia de prueba", ahora.AddHours(2), ahora);
        while (DateTime.UtcNow < ahora) { }
        var deLaVentana = new AsignacionOperadorDelegado(_soporte.Id, _personaB, "Consulta");
        _tenants.ListaAsignacionesOperadorDelegado.Add(deLaVentana);

        QueRigen().Should().BeEquivalentTo([filaExterna.Id, deLaVentana.Id]);
        Vigentes(_personaA).Should().Equal(filaExterna.Id);
        Vigentes(_personaB).Should().Equal(deLaVentana.Id);

        IEnumerable<Guid> QueRigen() =>
            TenantsBeneficiariosAutorizados.AsignacionesHeredadasQueRigen(_tenants).Select(f => f.Asignacion.Id).ToList();
        IEnumerable<Guid> Vigentes(Guid persona) =>
            TenantsBeneficiariosAutorizados.AsignacionesHeredadasVigentes(_tenants, persona, ahora)
                .Select(f => f.Asignacion.Id).ToList();
    }

    private void VentanaVigenteDe(Guid persona)
    {
        var ahora = DateTime.UtcNow;
        _soporte.ActivarParaSoporte("Incidencia de prueba", ahora.AddHours(2), ahora);
        _asignaciones.Agregar(new AsignacionOperadorDelegado(_soporte.Id, persona, "Consulta"));
    }

    private void VentanaCaducadaDe(Guid persona)
    {
        var ahora = DateTime.UtcNow;
        _soporte.ActivarParaSoporte("Incidencia de prueba", ahora.AddHours(-1), ahora.AddHours(-3));
        if (_asignaciones.Asignaciones.All(a => a.UsuarioId != persona))
            _asignaciones.Agregar(new AsignacionOperadorDelegado(_soporte.Id, persona, "Consulta"));
    }

    private Task<Result> AbrirAsync(Guid persona, Guid? delegacionId = null) =>
        new AbrirAccesoSoporteCommandHandler(
            new RepositorioConEspera(this), _asignaciones, _tenants, _registro, SesionDe(persona), _unidad, _transaccion)
        .Handle(new AbrirAccesoSoporteCommand(delegacionId ?? _soporte.Id, "Incidencia de prueba", 2), CancellationToken.None);

    private Task<Result> CerrarAsync(Guid persona, Guid? delegacionId = null) =>
        new CerrarAccesoSoporteCommandHandler(
            new RepositorioConEspera(this), _asignaciones, _tenants, _registro, SesionDe(persona), _unidad, _transaccion)
        .Handle(new CerrarAccesoSoporteCommand(delegacionId ?? _soporte.Id), CancellationToken.None);

    private CurrentUserServiceFalso SesionDe(Guid persona) =>
        new(persona, "Administrador", _plataforma.Id, tieneDobleFactorActivo: true, superoTotp: true);

    /// <summary><c>_mientrasEsperaElBloqueo</c> simula lo que otra transacción confirmó durante la espera.</summary>
    private sealed class RepositorioConEspera(VentanaDeSoporteDeUnaSolaPersonaTests prueba) : IDelegacionTenantRepository
    {
        public Task<DelegacionTenant?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            prueba._delegaciones.ObtenerPorIdAsync(id, cancellationToken);

        public Task<bool> BloquearYReleerAsync(Guid id, CancellationToken cancellationToken = default)
        {
            prueba._bloqueosDentroDeLaTransaccion.Add(prueba._transaccion.Abierta);
            prueba._mientrasEsperaElBloqueo?.Invoke();
            return prueba._delegaciones.BloquearYReleerAsync(id, cancellationToken);
        }

        public Task<bool> ExisteActivaAsync(
            Guid tenantConsultoraId, Guid tenantClienteId, CancellationToken cancellationToken = default) =>
            prueba._delegaciones.ExisteActivaAsync(tenantConsultoraId, tenantClienteId, cancellationToken);

        public void Agregar(DelegacionTenant delegacion) => prueba._delegaciones.Agregar(delegacion);
    }

    private sealed class TransaccionConAmbito : ITransaccionDeComando
    {
        public List<Guid?> Ambitos { get; } = [];
        public bool Abierta { get; private set; }
        public int ConRecuperacion { get; private set; }
        public bool Incierta { get; set; }

        public Task<Result> EjecutarConRecuperacionAsync(
            Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            ConRecuperacion++;
            return Incierta
                ? throw new ConfirmacionDeComandoInciertaException(new TimeoutException())
                : EjecutarAsync(operacion, cancellationToken);
        }

        public async Task<Result> EjecutarAsync(
            Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            Ambitos.Add(AmbitoTenantExplicito.TenantIdActual);
            Abierta = true;
            try
            {
                return await operacion(cancellationToken);
            }
            finally
            {
                Abierta = false;
            }
        }
    }

    private sealed class RegistroActividadFalso : IRegistroActividadSoporteRepository
    {
        public List<RegistroActividadSoporte> Registros { get; } = [];

        public void Agregar(RegistroActividadSoporte registro) => Registros.Add(registro);

        public Task<IReadOnlyList<RegistroActividadSoporte>> ObtenerPorDelegacionAsync(
            Guid delegacionTenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RegistroActividadSoporte>>(Registros);
    }
}
