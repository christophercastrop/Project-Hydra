using CaeManager.Application.Clientes;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Operaciones;
using CaeManager.Application.Tests.Operaciones.IncorporacionCartera;
using CaeManager.Application.Usuarios.Commands.AsignarCarteraGestorCae;
using CaeManager.Application.Usuarios.Queries.ObtenerResponsabilidadesDeGestorCae;
using CaeManager.Domain.Common;
using CaeManager.Domain.Operaciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Usuarios;

/// <summary>
/// Q25, PR-6: asignar y retirar la responsabilidad Inbound de un Gestor CAE sobre un Tenant TCE, es decir, abrir o cerrar
/// su Asignación de Cartera Inbound bajo la Asignación de Operación Inbound vigente de su Operador CAE. Las negativas de
/// autorización y el ámbito viven aquí; que <c>ResponsabilidadInbound</c> lea y escriba bajo la RLS real lo prueba
/// <c>ResponsabilidadInboundBajoRuntimeTests</c> en integración.
/// </summary>
public class ResponsabilidadInboundGestorCaeCommandsTests
{
    private static readonly Guid Operador = Guid.NewGuid();
    private static readonly Guid OtroOperador = Guid.NewGuid();
    private static readonly Guid TenantTce = Guid.NewGuid();
    private static readonly Guid TenantTceDeOtro = Guid.NewGuid();
    private static readonly Guid Actor = Guid.NewGuid();
    private static readonly Guid Gestor = Guid.NewGuid();

    private sealed class Escenario
    {
        public ResponsabilidadInboundFalsa Inbound { get; } =
            new ResponsabilidadInboundFalsa().ConOperacion(Operador, TenantTce, "TCE").ConOperacion(OtroOperador, TenantTceDeOtro, "Ajeno");
        public TransaccionDeComandoFalsa Transaccion { get; } = new();
        public BloqueoCarteraUsuarioFalso Bloqueo { get; } = new();
        public DirectorioRolesEnOrigen Directorio { get; } = new();
        public string? RolDeSesion { get; init; } = "Administrador";
        public DestinoCartera? Destino { get; init; } = new(Activa: true, RolEfectivo: "GestorCae", CoordinadorUsuarioId: null, EsOperadorDelegado: false);

        public Escenario ActorConRol(string rol)
        {
            Directorio.Asignar(Actor, Operador, rol);
            return this;
        }

        private CurrentUserServicePorAmbito Usuario => new(Actor, Operador, RolDeSesion);

        public Task<IReadOnlyList<ResponsabilidadDeGestorCae>> Consultar() =>
            new ObtenerResponsabilidadesDeGestorCaeQueryHandler(
                    Usuario, Directorio, new DirectorioDestinosCarteraFalso(Destino), Inbound)
                .Handle(new ObtenerResponsabilidadesDeGestorCaeQuery(Gestor), default);

        public Task<Result> Asignar(Guid tenantTce, IDirectorioDestinosCartera? destinos = null) =>
            new AsignarResponsabilidadInboundCommandHandler(
                    Usuario, Directorio, destinos ?? new DirectorioDestinosCarteraFalso(Destino), Inbound, Transaccion, Bloqueo)
                .Handle(new AsignarResponsabilidadInboundCommand(Gestor, tenantTce), default);

        public Task<Result> Retirar(Guid tenantTce, IDirectorioDestinosCartera? destinos = null) =>
            new RetirarResponsabilidadInboundCommandHandler(
                    Usuario, Directorio, destinos ?? new DirectorioDestinosCarteraFalso(Destino), Inbound, Transaccion, Bloqueo)
                .Handle(new RetirarResponsabilidadInboundCommand(Gestor, tenantTce), default);
    }

    private static void NadaEscrito(Escenario e)
    {
        e.Inbound.TenantsAlEscribir.Should().BeEmpty();
        e.Inbound.TenantsAlGuardar.Should().BeEmpty();
        e.Transaccion.Ejecutadas.Should().Be(0);
    }

    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    [InlineData("CoordinadorCae")]
    public async Task La_consulta_distingue_asignables_y_retirables_solo_del_Operador_CAE_y_la_persona(string rol)
    {
        var e = new Escenario { RolDeSesion = rol, Destino = new(true, "GestorCae", Actor, false) }.ActorConRol(rol);
        var anterior = Guid.NewGuid();
        e.Inbound.ConCartera(Operador, anterior, Gestor)
            .ConCartera(OtroOperador, TenantTceDeOtro, Gestor)
            .ConCartera(Operador, TenantTce, Guid.NewGuid());

        (await e.Consultar()).Should().BeEquivalentTo(new[]
        {
            new ResponsabilidadDeGestorCae(anterior, "Organización", true),
            new ResponsabilidadDeGestorCae(TenantTce, "TCE", false),
        });
        e.Inbound.ConCartera(Operador, TenantTce, Gestor);
        (await e.Consultar()).Should().HaveCount(2).And.OnlyContain(f => f.EsResponsable);
        NadaEscrito(e);
    }

    [Theory]
    [InlineData("Consulta")]
    [InlineData("GestorCae")]
    [InlineData("CoordinadorCae")]
    public async Task Sin_autoridad_o_fuera_del_equipo_no_se_revelan_ni_operaciones_ni_responsabilidades(string rol)
    {
        var e = new Escenario { RolDeSesion = rol }.ActorConRol(rol);
        e.Inbound.ConCartera(Operador, TenantTce, Gestor);
        (await e.Consultar()).Should().BeEmpty();
        NadaEscrito(e);
    }

    [Fact]
    public async Task Para_una_cuenta_desactivada_solo_se_ofrecen_retiradas()
    {
        var e = new Escenario { Destino = new(false, "GestorCae", null, false) }.ActorConRol("Administrador");
        var anterior = Guid.NewGuid();
        e.Inbound.ConCartera(Operador, anterior, Gestor);
        (await e.Consultar()).Should().ContainSingle().Which.Should().Be(new ResponsabilidadDeGestorCae(anterior, "Organización", true));
        NadaEscrito(e);
    }

    // --- Asignar ---

    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    [InlineData("CoordinadorCae")]
    public async Task Con_la_operacion_Inbound_vigente_crea_la_cartera_con_el_Tenant_TCE_como_ambito(string rol)
    {
        var e = new Escenario { RolDeSesion = rol, Destino = new(true, "GestorCae", Actor, false) }.ActorConRol(rol);

        var resultado = await e.Asignar(TenantTce);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        var cartera = e.Inbound.Carteras.Should().ContainSingle().Subject;
        cartera.Should().BeEquivalentTo(new { TenantTceId = TenantTce, OperadorTenantId = Operador, UsuarioId = Gestor, Rol = "GestorCae", Actor = (Guid?)Actor });
        e.Inbound.TenantsAlEscribir.Should().Equal([TenantTce]);
        e.Inbound.TenantsAlGuardar.Should().Equal([TenantTce]);
        e.Bloqueo.Compartidos.Should().Equal(Gestor);
        e.Transaccion.Confirmadas.Should().Be(1);
    }

    [Fact]
    public async Task Sin_operacion_vigente_no_se_asigna_y_no_se_escribe_nada()
    {
        var e = new Escenario().ActorConRol("Administrador");

        (await e.Asignar(Guid.NewGuid())).Error.Should().Be(ResponsabilidadInboundGestorCae.OrganizacionNoAsignable);
        NadaEscrito(e);
    }

    [Fact]
    public async Task Con_la_operacion_de_otro_Operador_CAE_no_se_asigna_y_no_se_escribe_nada()
    {
        var e = new Escenario().ActorConRol("Administrador");

        (await e.Asignar(TenantTceDeOtro)).Error.Should().Be(ResponsabilidadInboundGestorCae.OrganizacionNoAsignable);
        NadaEscrito(e);
    }

    [Theory]
    [InlineData("Consulta")]
    [InlineData("GestorCae")]
    public async Task Consulta_y_Gestor_CAE_no_asignan_ni_retiran(string rol)
    {
        var e = new Escenario { RolDeSesion = rol }.ActorConRol(rol);
        e.Inbound.ConCartera(Operador, TenantTce, Gestor);

        (await e.Asignar(TenantTce)).Error.Should().Be(AutoridadSobreCarteraDeGestorCae.SinAutoridad);
        (await e.Retirar(TenantTce)).Error.Should().Be(AutoridadSobreCarteraDeGestorCae.SinAutoridad);
        NadaEscrito(e);
        e.Inbound.Carteras.Should().ContainSingle(c => c.Cierre == null);
    }

    [Theory]
    [InlineData("GestorCae", true)]
    [InlineData("GestorCae", false)]
    [InlineData("Consulta", true)]
    public async Task Para_un_Coordinador_CAE_una_cuenta_de_otro_equipo_equivale_a_una_inexistente(string rol, bool activa)
    {
        var e = new Escenario { RolDeSesion = "CoordinadorCae", Destino = new(activa, rol, Guid.NewGuid(), false) }
            .ActorConRol("CoordinadorCae");
        e.Inbound.ConCartera(Operador, TenantTce, Gestor);

        var sinDestino = new Escenario { RolDeSesion = "CoordinadorCae", Destino = null }.ActorConRol("CoordinadorCae");
        var inexistente = await sinDestino.Asignar(TenantTce);
        inexistente.Error.Should().Be(AutoridadSobreCarteraDeGestorCae.GestorNoAlcanzable);
        (await e.Asignar(TenantTce)).Error.Should().Be(inexistente.Error);
        (await e.Retirar(TenantTce)).Error.Should().Be(inexistente.Error);
        NadaEscrito(e);
    }

    [Fact]
    public async Task Si_ya_es_responsable_no_se_abre_otra_y_se_deshace()
    {
        var e = new Escenario().ActorConRol("Administrador");
        e.Inbound.ConCartera(Operador, TenantTce, Gestor);

        (await e.Asignar(TenantTce)).Error.Should().Be(ResponsabilidadInboundGestorCae.YaEsResponsable);
        e.Inbound.Carteras.Should().ContainSingle();
        e.Inbound.TenantsAlGuardar.Should().BeEmpty();
        e.Transaccion.Deshechas.Should().Be(1);
    }

    [Fact]
    public async Task A_un_Gestor_CAE_desactivado_no_se_le_asigna_pero_se_le_puede_retirar()
    {
        var e = new Escenario { Destino = new(Activa: false, "GestorCae", null, false) }.ActorConRol("Administrador");
        e.Inbound.ConCartera(Operador, TenantTce, Gestor);

        (await e.Asignar(TenantTce)).Error.Should().Be(ResponsabilidadInboundGestorCae.GestorDesactivado);
        e.Transaccion.Ejecutadas.Should().Be(0, "se rechaza antes de abrir la transacción");

        (await e.Retirar(TenantTce)).EsExitoso.Should().BeTrue();
        e.Inbound.Carteras.Should().ContainSingle().Which.Cierre.Should().Be(MotivoCierreAsignacion.RetiradaPorElOperador);
    }

    [Fact]
    public async Task La_autoridad_se_vuelve_a_comprobar_bajo_el_candado_y_si_se_pierde_no_se_escribe()
    {
        var e = new Escenario().ActorConRol("Administrador");
        e.Bloqueo.AlTomarElCompartido = () => e.Directorio.Asignar(Actor, Operador, "Consulta");

        var resultado = await e.Asignar(TenantTce);

        resultado.EsFallido.Should().BeTrue("el rol del actor cambió mientras esperaba el candado compartido del Gestor CAE");
        e.Bloqueo.Compartidos.Should().Equal(Gestor);
        e.Inbound.Carteras.Should().BeEmpty();
        e.Inbound.TenantsAlEscribir.Should().BeEmpty();
        e.Inbound.TenantsAlGuardar.Should().BeEmpty();
        e.Transaccion.Confirmadas.Should().Be(0);
    }

    private static async Task<(Escenario Escenario, Result Resultado)> EjecutarConCambioDeDestino(bool retirar)
    {
        var e = new Escenario { RolDeSesion = "CoordinadorCae" }.ActorConRol("CoordinadorCae");
        var destino = new DestinoCartera(true, "GestorCae", Actor, false);
        var destinos = new DirectorioDestinosPorUsuario();
        destinos.Cuentas[Gestor] = destino;
        e.Bloqueo.AlTomarElCompartido = () =>
            destinos.Cuentas[Gestor] = destino with { CoordinadorUsuarioId = Guid.NewGuid() };

        if (retirar)
        {
            e.Inbound.ConCartera(Operador, TenantTce, Gestor);
            return (e, await e.Retirar(TenantTce, destinos));
        }

        return (e, await e.Asignar(TenantTce, destinos));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_el_Gestor_CAE_cambia_de_equipo_al_tomar_el_candado_su_responsabilidad_Inbound_no_cambia(bool retirar)
    {
        var (e, resultado) = await EjecutarConCambioDeDestino(retirar);

        resultado.Error.Should().Be(AutoridadSobreCarteraDeGestorCae.GestorNoAlcanzable);
        resultado.Error.Mensaje.Should().Be(AutoridadSobreCarteraDeGestorCae.GestorNoAlcanzable.Mensaje);
        e.Bloqueo.Compartidos.Should().Equal(Gestor);
        e.Inbound.TenantsAlEscribir.Should().BeEmpty();
        e.Inbound.TenantsAlGuardar.Should().BeEmpty();
        e.Inbound.Carteras.Count(c => c.Cierre is null).Should().Be(retirar ? 1 : 0);
        e.Transaccion.Deshechas.Should().Be(1);
    }

    [Fact]
    public async Task Una_carrera_perdida_al_guardar_devuelve_NoGuardada_y_se_deshace()
    {
        var e = new Escenario().ActorConRol("Administrador");
        e.Inbound.PierdeLaCarrera = true;

        (await e.Asignar(TenantTce)).Error.Should().Be(ResponsabilidadInboundGestorCae.NoGuardada);
        e.Transaccion.Deshechas.Should().Be(1);
        e.Transaccion.Confirmadas.Should().Be(0);
    }

    // --- Retirar ---

    [Fact]
    public async Task Retirar_cierra_con_RetiradaPorElOperador_con_el_Tenant_TCE_como_ambito_y_no_toca_a_otros_Gestores_CAE()
    {
        var otroGestor = Guid.NewGuid();
        var e = new Escenario().ActorConRol("Administrador");
        e.Inbound.ConCartera(Operador, TenantTce, Gestor).ConCartera(Operador, TenantTce, otroGestor);

        var resultado = await e.Retirar(TenantTce);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        e.Inbound.Carteras.Single(c => c.UsuarioId == Gestor).Cierre.Should().Be(MotivoCierreAsignacion.RetiradaPorElOperador);
        e.Inbound.Carteras.Single(c => c.UsuarioId == otroGestor).Cierre.Should().BeNull();
        e.Inbound.TenantsAlEscribir.Should().Equal([TenantTce]);
        e.Inbound.TenantsAlGuardar.Should().Equal([TenantTce]);
        e.Transaccion.Confirmadas.Should().Be(1);
    }

    [Fact]
    public async Task Retirar_a_quien_no_es_responsable_devuelve_NoEsResponsable_y_no_escribe()
    {
        var e = new Escenario().ActorConRol("Administrador");
        e.Inbound.ConCartera(Operador, TenantTce, Guid.NewGuid());

        (await e.Retirar(TenantTce)).Error.Should().Be(ResponsabilidadInboundGestorCae.NoEsResponsable);
        NadaEscrito(e);
    }

    [Fact]
    public async Task Retirar_no_ve_la_cartera_del_mismo_Gestor_CAE_bajo_otro_Operador_CAE()
    {
        var e = new Escenario().ActorConRol("Administrador");
        e.Inbound.ConCartera(OtroOperador, TenantTceDeOtro, Gestor);

        (await e.Retirar(TenantTceDeOtro)).Error.Should().Be(ResponsabilidadInboundGestorCae.NoEsResponsable);
        NadaEscrito(e);
        e.Inbound.Carteras.Should().ContainSingle(c => c.Cierre == null);
    }
}
