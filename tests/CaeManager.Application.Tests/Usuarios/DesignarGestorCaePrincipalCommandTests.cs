using CaeManager.Application.Clientes;
using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Application.Tests.Operaciones.IncorporacionCartera;
using CaeManager.Application.Usuarios.Commands.AsignarCarteraGestorCae;
using CaeManager.Application.Usuarios.Commands.DesignarGestorCaePrincipal;
using CaeManager.Application.Usuarios.Queries.ObtenerPersonasConCartera;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Usuarios;

/// <summary>
/// Designar al principal de una Asignación de Operación y el relevo automático al Coordinador
/// CAE cuando la cartera principal se retira (ADR-011 § 2.7, enmienda 2026-10-08). Las negativas
/// de autorización viven aquí; que el cambio de marca no viole el índice único bajo runtime y
/// RLS lo prueba <c>PrincipalDeCarteraBajoRuntimeTests</c> en integración.
/// </summary>
public class DesignarGestorCaePrincipalCommandTests
{
    private static readonly Guid Operador = Guid.NewGuid();
    private static readonly Guid OtroOperador = Guid.NewGuid();
    private static readonly Guid TenantTalveg = Guid.NewGuid(); // Tenant de origen de las cuentas de Soporte TALVEG
    private static readonly Guid Propietario = Guid.NewGuid();
    private static readonly Guid Operacion = Guid.NewGuid();
    private static readonly Guid Actor = Guid.NewGuid();
    private static readonly Guid Coordinador1 = Guid.NewGuid();
    private static readonly Guid Coordinador2 = Guid.NewGuid();
    private static readonly Guid GestorA = Guid.NewGuid(); // equipo de Coordinador1, principal de partida
    private static readonly Guid GestorB = Guid.NewGuid(); // equipo de Coordinador1, apoyo
    private static readonly Guid GestorC = Guid.NewGuid(); // equipo de Coordinador2, apoyo

    private sealed class DirectorioPorUsuario : IDirectorioDestinosCartera
    {
        public Dictionary<Guid, DestinoCartera> Cuentas { get; } = [];

        public Task<DestinoCartera?> ObtenerAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Cuentas.GetValueOrDefault(usuarioId));
    }

    private sealed class Escenario
    {
        public CatalogoIncorporacionCarteraFalso Catalogo { get; } = new();
        public TransaccionDeComandoFalsa Transaccion { get; } = new();
        public BloqueoCarteraUsuarioFalso Bloqueo { get; } = new();
        public DirectorioRolesEnOrigen Roles { get; } = new();
        public DirectorioPorUsuario Cuentas { get; } = new();

        /// <summary>Asignaciones de Operación que leen los perfiles de la vía sin cartera (Coordinador CAE, Consulta).</summary>
        public List<Domain.Operaciones.AsignacionOperacion> Operaciones { get; } = [];
        public OutboundCerradoTenantTecFijo Outbound { get; init; } = OutboundCerradoTenantTecFijo.Abierto();
        public Guid ActorId { get; init; } = Actor;
        public Guid TenantOrigen { get; init; } = Operador;
        private string? _rolDeSesion = "Administrador";
        private bool _rolDeSesionFijado;

        /// <summary>
        /// Rol efectivo de la sesión en el Tenant de origen. Si el test no lo fija, es el que
        /// <see cref="ActorConRol"/> da en Identity: una sesión normal, abierta con ese rol.
        /// </summary>
        public string? RolDeSesion
        {
            get => _rolDeSesion;
            init { _rolDeSesion = value; _rolDeSesionFijado = true; }
        }

        public Escenario()
        {
            Cuenta(GestorA, "GestorCae", Coordinador1);
            Cuenta(GestorB, "GestorCae", Coordinador1);
            Cuenta(GestorC, "GestorCae", Coordinador2);
            Cuenta(Coordinador1, "CoordinadorCae", null);
            Cuenta(Coordinador2, "CoordinadorCae", null);
            Cartera(GestorA, principal: true);
            Cartera(GestorB);
            Cartera(GestorC);
        }

        public void Cuenta(Guid usuarioId, string rol, Guid? coordinador, bool activa = true)
        {
            Cuentas.Cuentas[usuarioId] = new DestinoCartera(activa, rol, coordinador, EsOperadorDelegado: false);
            Roles.Asignar(usuarioId, Operador, rol);
            if (!activa) Roles.Desactivar(usuarioId);
        }

        public void PonerFechaDeFin(Guid usuarioId)
        {
            var i = Catalogo.CarterasVivas.FindIndex(c => c.Cartera.UsuarioId == usuarioId);
            Catalogo.CarterasVivas[i] = (Operador, Catalogo.CarterasVivas[i].Cartera with { VigenciaHasta = DateTime.UtcNow.AddDays(10) });
        }

        public void Cartera(Guid usuarioId, bool principal = false, string rol = "GestorCae") =>
            Catalogo.CarterasVivas.Add((Operador, new CarteraVivaDeOperacion(
                Operacion, Propietario, "Talleres Norte", usuarioId, rol, principal, null)));

        public Escenario ActorConRol(string rol)
        {
            Roles.Asignar(ActorId, TenantOrigen, rol);
            if (!_rolDeSesionFijado)
                _rolDeSesion = rol;
            return this;
        }

        public Guid? Principal => Catalogo.CarterasVivas
            .Where(c => c.Cartera.AsignacionOperacionId == Operacion && c.Cartera.EsPrincipal)
            .Select(c => (Guid?)c.Cartera.UsuarioId)
            .SingleOrDefault();

        public IEnumerable<Guid> ConCartera => Catalogo.CarterasVivas.Select(c => c.Cartera.UsuarioId);

        public DesignarGestorCaePrincipalCommandHandler Handler() => new(
            new CurrentUserServicePorAmbito(ActorId, TenantOrigen, RolDeSesion), Roles, Cuentas, Catalogo, Transaccion, Bloqueo, Outbound);

        public Task<Domain.Common.Result> Designar(Guid usuarioId, Guid? operacion = null) =>
            Handler().Handle(new DesignarGestorCaePrincipalCommand(operacion ?? Operacion, usuarioId), default);

        public void NadaCambio()
        {
            Principal.Should().Be(GestorA);
            Catalogo.CambiosDeMarca.Should().BeEmpty();
        }
    }

    // ---------- Sin acceso temporal ----------

    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    public async Task Quien_tiene_un_acceso_con_fecha_de_fin_no_puede_ser_el_principal(string rol)
    {
        var e = new Escenario().ActorConRol(rol);
        e.PonerFechaDeFin(GestorB);

        (await e.Designar(GestorB)).Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.DestinoConFechaDeFin);

        e.NadaCambio();
        e.Catalogo.CarterasVivas.Single(c => c.Cartera.UsuarioId == GestorB).Cartera.VigenciaHasta
            .Should().NotBeNull("designar no le alarga el acceso en silencio");
        e.Transaccion.Confirmadas.Should().Be(0);
    }

    [Fact]
    public async Task Un_principal_que_ya_tenia_fecha_de_fin_no_se_confirma_pero_se_puede_sustituir()
    {
        var e = new Escenario().ActorConRol("Administrador");
        e.PonerFechaDeFin(GestorA);

        (await e.Designar(GestorA)).Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.DestinoConFechaDeFin);
        e.NadaCambio();

        (await e.Designar(GestorB)).EsExitoso.Should().BeTrue();
        e.Principal.Should().Be(GestorB);
    }

    // ---------- Quién puede ----------

    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    public async Task Administrador_y_Direccion_CAE_pasan_la_marca_apagando_guardando_y_encendiendo_en_el_Tenant_propietario(string rol)
    {
        var e = new Escenario().ActorConRol(rol);

        var resultado = await e.Designar(GestorC);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        e.Principal.Should().Be(GestorC);
        e.ConCartera.Should().BeEquivalentTo([GestorA, GestorB, GestorC], "quien pierde la marca conserva su cartera, ahora de apoyo");
        // El índice único de principal no es diferible: apagar, guardar, encender, guardar.
        e.Catalogo.CambiosDeMarca.Select(c => (c.Paso, c.UsuarioId, c.TenantActivo)).Should().Equal(
            ("apagar", GestorA, Propietario),
            ("guardar", Guid.Empty, Propietario),
            ("encender", GestorC, Propietario),
            ("guardar", Guid.Empty, Propietario));
        e.Transaccion.Confirmadas.Should().Be(1);
        e.Bloqueo.Compartidos.Should().Equal(GestorC);
    }

    [Theory]
    [InlineData("GestorCae")]
    [InlineData("Consulta")]
    [InlineData("Cliente")]
    public async Task Un_Gestor_CAE_o_un_rol_sin_gestion_no_designa_principal(string rol)
    {
        var e = new Escenario { RolDeSesion = rol }.ActorConRol(rol);

        var resultado = await e.Designar(GestorB);

        resultado.Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.SinAutoridad);
        e.NadaCambio();
        e.Transaccion.Ejecutadas.Should().Be(0);
    }

    [Fact]
    public async Task Un_Gestor_CAE_no_se_designa_a_si_mismo_aunque_tenga_cartera_de_apoyo()
    {
        var e = new Escenario { ActorId = GestorB, RolDeSesion = "GestorCae" };

        (await e.Designar(GestorB)).Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.SinAutoridad);
        e.NadaCambio();
    }

    [Fact]
    public async Task Una_cuenta_degradada_en_Identity_no_designa_aunque_la_sesion_diga_Administrador()
    {
        // El rol efectivo de la sesión en origen es Administrador (sesión anterior a un cambio de
        // rol); en Identity, sobre su Tenant de origen, ya es Gestor CAE.
        var degradado = new Escenario { RolDeSesion = "Administrador" }.ActorConRol("GestorCae");
        (await degradado.Designar(GestorB)).Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.SinAutoridad);
        degradado.NadaCambio();
    }

    /// <summary>
    /// Decide el rol efectivo de la sesión en el Tenant de origen, no el de la cuenta en Identity
    /// (decisión P7; mismo criterio que <c>ObtenerCapasCalendarioQuery</c>). Una sesión de login
    /// local limitada a Consulta, o abierta antes de que se le concediera Dirección CAE, no
    /// designa con el rol que la cuenta tiene en Identity.
    /// </summary>
    [Theory]
    [InlineData("Consulta")]
    [InlineData("GestorCae")]
    public async Task Una_sesion_con_menos_rol_que_la_cuenta_no_designa_con_el_rol_de_Identity(string rolDeSesion)
    {
        var e = new Escenario { RolDeSesion = rolDeSesion }.ActorConRol("DireccionCae");

        (await e.Designar(GestorB)).Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.SinAutoridad);
        e.NadaCambio();
        e.Transaccion.Ejecutadas.Should().Be(0);
    }

    [Fact]
    public async Task El_rol_de_la_cuenta_en_otro_Tenant_no_da_autoridad_en_el_Operador_CAE()
    {
        // La sesión dice Dirección CAE, pero Identity solo se lo da en otro Tenant, no en su Tenant
        // de origen (el Operador CAE cuyas carteras toca).
        var e = new Escenario { RolDeSesion = "DireccionCae" };
        e.Roles.Asignar(Actor, OtroOperador, "DireccionCae");

        (await e.Designar(GestorB)).Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.SinAutoridad);
        e.NadaCambio();
    }

    [Fact]
    public async Task Un_Gestor_CAE_fuera_de_la_cartera_de_esa_operacion_no_designa_ni_se_designa()
    {
        var fuera = Guid.NewGuid();
        var e = new Escenario { ActorId = fuera, RolDeSesion = "GestorCae" };
        e.Cuenta(fuera, "GestorCae", Coordinador1);

        (await e.Designar(fuera)).Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.SinAutoridad);
        (await e.Designar(GestorB)).Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.SinAutoridad);
        e.NadaCambio();
    }

    [Fact]
    public async Task Soporte_TALVEG_sin_Sesion_Privilegiada_no_cambia_el_principal_de_un_Operador_CAE()
    {
        // Su cuenta es Administrador del Tenant de TALVEG, con sesión normal (sin Sesión
        // Privilegiada): pasa la puerta de rol, pero las carteras se leen acotadas a ese Tenant de
        // origen, que no tiene esta operación. Test de regresión del acotado, anterior a este cambio.
        var e = new Escenario { TenantOrigen = TenantTalveg }.ActorConRol("Administrador");

        (await e.Designar(GestorB)).Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.DestinoSinCartera);
        e.NadaCambio();
        e.Transaccion.Ejecutadas.Should().Be(0);
    }

    [Fact]
    public async Task Una_cuenta_desactivada_no_designa_aunque_su_sesion_siga_viva()
    {
        var e = new Escenario().ActorConRol("Administrador");
        e.Roles.Desactivar(Actor);

        (await e.Designar(GestorB)).Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.SinAutoridad);
        e.NadaCambio();
    }

    [Fact]
    public async Task Sin_rol_de_negocio_en_la_sesion_no_se_designa()
    {
        var e = new Escenario { RolDeSesion = null }.ActorConRol("Administrador");

        (await e.Designar(GestorB)).Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.SinAutoridad);
        e.NadaCambio();
    }

    [Fact]
    public async Task El_Administrador_de_otro_Operador_CAE_no_ve_esa_operacion_ni_cambia_su_principal()
    {
        var e = new Escenario { TenantOrigen = OtroOperador }.ActorConRol("Administrador");

        (await e.Designar(GestorB)).Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.DestinoSinCartera);
        e.NadaCambio();
    }

    // ---------- Coordinador CAE ----------

    [Fact]
    public async Task Un_Coordinador_CAE_designa_dentro_de_su_equipo()
    {
        var e = new Escenario { ActorId = Coordinador1, RolDeSesion = "CoordinadorCae" };

        (await e.Designar(GestorB)).EsExitoso.Should().BeTrue();
        e.Principal.Should().Be(GestorB);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Para_un_Coordinador_CAE_un_destino_de_otro_equipo_equivale_a_uno_inexistente(bool activa)
    {
        var e = new Escenario { ActorId = Coordinador2, RolDeSesion = "CoordinadorCae" };
        e.Cuenta(GestorB, "GestorCae", Coordinador1, activa);

        var inexistente = await e.Designar(Guid.NewGuid());
        inexistente.Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.DestinoSinCartera);
        (await e.Designar(GestorB)).Error.Should().Be(inexistente.Error);
        e.NadaCambio();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_destino_de_su_equipo_y_con_cartera_se_valida_su_actividad_antes_del_equipo_del_principal_actual(bool activa)
    {
        // GestorC le reporta a Coordinador2, pero el principal actual (GestorA) es del equipo de Coordinador1.
        var e = new Escenario { ActorId = Coordinador2, RolDeSesion = "CoordinadorCae" };
        e.Cuenta(GestorC, "GestorCae", Coordinador2, activa);

        (await e.Designar(GestorC)).Error.Should().Be(activa
            ? DesignarGestorCaePrincipalCommandHandler.PrincipalActualFueraDelEquipo
            : DesignarGestorCaePrincipalCommandHandler.DestinoDesactivado);
        e.NadaCambio();
        e.Transaccion.Ejecutadas.Should().Be(0);
    }

    [Fact]
    public async Task Sin_cartera_del_destino_en_la_operacion_no_se_revela_el_equipo_del_principal_actual()
    {
        var e = new Escenario { ActorId = Coordinador2, RolDeSesion = "CoordinadorCae" };
        e.Catalogo.CarterasVivas.RemoveAll(c => c.Cartera.UsuarioId == GestorC);

        (await e.Designar(GestorC)).Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.DestinoSinCartera);
        e.NadaCambio();
        e.Transaccion.Ejecutadas.Should().Be(0);
    }

    [Fact]
    public async Task El_Coordinador_CAE_que_es_el_principal_actual_designa_a_cualquiera_con_cartera()
    {
        var e = new Escenario { ActorId = Coordinador2, RolDeSesion = "CoordinadorCae" };
        e.Catalogo.CarterasVivas.Clear();
        e.Cartera(Coordinador2, principal: true, rol: "CoordinadorCae");
        e.Cartera(GestorB); // no le reporta

        (await e.Designar(GestorB)).EsExitoso.Should().BeTrue();
        e.Principal.Should().Be(GestorB);
        e.ConCartera.Should().Contain(Coordinador2, "su cartera sigue viva, sin la marca");
    }

    [Fact]
    public async Task Un_Coordinador_CAE_puede_ser_el_destino_con_su_cartera_propia()
    {
        var e = new Escenario().ActorConRol("DireccionCae");
        e.Cartera(Coordinador1, rol: "CoordinadorCae");

        (await e.Designar(Coordinador1)).EsExitoso.Should().BeTrue();
        e.Principal.Should().Be(Coordinador1);
    }

    // ---------- Destino ----------

    [Fact]
    public async Task El_destino_necesita_cartera_viva_bajo_esa_operacion()
    {
        var e = new Escenario().ActorConRol("Administrador");
        var sinCartera = Guid.NewGuid();
        e.Cuenta(sinCartera, "GestorCae", Coordinador1);

        (await e.Designar(sinCartera)).Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.DestinoSinCartera);
        (await e.Designar(GestorB, operacion: Guid.NewGuid())).Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.DestinoSinCartera);
        e.NadaCambio();
    }

    [Theory]
    [InlineData("Administrador")]
    [InlineData("CoordinadorCae")]
    public async Task Una_cuenta_bajo_su_autoridad_desactivada_no_puede_ser_el_principal(string rol)
    {
        var e = new Escenario { ActorId = rol == "CoordinadorCae" ? Coordinador1 : Actor }.ActorConRol(rol);
        e.Cuenta(GestorB, "GestorCae", Coordinador1, activa: false);

        (await e.Designar(GestorB)).Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.DestinoDesactivado);
        e.NadaCambio();
    }

    [Fact]
    public async Task Designar_a_quien_ya_es_el_principal_no_escribe_nada()
    {
        var e = new Escenario().ActorConRol("Administrador");

        (await e.Designar(GestorA)).EsExitoso.Should().BeTrue();
        e.NadaCambio();
        e.Transaccion.Ejecutadas.Should().Be(0);
    }

    [Fact]
    public async Task Sin_principal_previo_solo_se_enciende_la_marca()
    {
        var e = new Escenario().ActorConRol("Administrador");
        e.Catalogo.CarterasVivas.Clear();
        e.Cartera(GestorA);
        e.Cartera(GestorB);

        (await e.Designar(GestorB)).EsExitoso.Should().BeTrue();
        e.Principal.Should().Be(GestorB);
        e.Catalogo.CambiosDeMarca.Select(c => c.Paso).Should().Equal("encender", "guardar");
    }

    [Fact]
    public async Task Si_el_guardado_pierde_la_carrera_el_comando_falla_y_la_transaccion_se_deshace()
    {
        var e = new Escenario().ActorConRol("Administrador");
        e.Catalogo.PierdeLaCarrera = true;

        (await e.Designar(GestorB)).Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.CambioMientrasDecidias);
        e.Transaccion.Deshechas.Should().Be(1);
        e.Transaccion.Confirmadas.Should().Be(0);
    }

    // ---------- D3, R1 (DECISION_LOG 2026-11-20, punto 5) ----------

    /// <summary>La misma operación, sin principal: GestorA conserva su cartera, ya sin la marca.</summary>
    private static Escenario SinPrincipal(OutboundCerradoTenantTecFijo outbound)
    {
        var e = new Escenario { Outbound = outbound }.ActorConRol("Administrador");
        e.Catalogo.CarterasVivas.RemoveAll(c => c.Cartera.UsuarioId == GestorA);
        e.Cartera(GestorA);
        return e;
    }

    private static OutboundCerradoTenantTecFijo CerradoPara(bool beneficiario, bool operador) =>
        new(t => (beneficiario && t == Propietario) || (operador && t == Operador));

    [Theory]
    [InlineData(true, false)]  // Tenant beneficiario cerrado
    [InlineData(false, true)]  // Tenant de origen del Operador CAE externo cerrado
    [InlineData(true, true)]   // los dos
    public async Task D3_designar_sin_principal_actual_se_deniega_con_Outbound_cerrado(bool beneficiario, bool operador)
    {
        var e = SinPrincipal(CerradoPara(beneficiario, operador));

        var resultado = await e.Designar(GestorC);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ErroresLimiteTenantTec.OutboundCerrado.Codigo);
        e.Principal.Should().BeNull("asumir sin una baja previa no deja principal con Outbound cerrado");
        e.Catalogo.CambiosDeMarca.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task D3_designar_con_principal_actual_sustituye_aunque_Outbound_este_cerrado(bool beneficiario, bool operador)
    {
        var outbound = CerradoPara(beneficiario, operador);
        var e = new Escenario { Outbound = outbound }.ActorConRol("Administrador");

        var resultado = await e.Designar(GestorC);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        e.Principal.Should().Be(GestorC, "la sustitución, como el relevo, no amplía y sigue permitida");
        outbound.Preguntados.Should().BeEmpty("con principal actual no se consulta la línea Outbound");
    }

    [Fact]
    public async Task D3_designar_sin_principal_con_los_dos_abiertos_no_cambia_y_pregunta_por_los_dos()
    {
        var outbound = OutboundCerradoTenantTecFijo.Abierto();
        var e = SinPrincipal(outbound);

        var resultado = await e.Designar(GestorC);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        e.Principal.Should().Be(GestorC);
        e.Catalogo.CambiosDeMarca.Select(c => (c.Paso, c.UsuarioId)).Should().Equal(
            ("encender", GestorC), ("guardar", Guid.Empty));
        // Cada Tenant se lee con él mismo como Tenant activo.
        outbound.Ambitos.Should().Equal((Operador, (Guid?)Operador), (Propietario, (Guid?)Propietario));
    }

    /// <summary>
    /// La regla única de D3 (<see cref="EscaladoDePrincipalDeCartera.BeneficiariosDondeSePuedeAsumirAsync"/>) sin
    /// operaciones sin principal no pregunta por ningún Tenant, tampoco por el de origen del Operador CAE externo.
    /// </summary>
    [Fact]
    public async Task D3_la_regla_sin_Tenants_beneficiarios_no_pregunta_por_ninguno()
    {
        var outbound = OutboundCerradoTenantTecFijo.Abierto();

        var abiertos = await EscaladoDePrincipalDeCartera.BeneficiariosDondeSePuedeAsumirAsync(
            outbound, [], Operador, default);

        abiertos.Should().BeEmpty();
        outbound.Preguntados.Should().BeEmpty();
    }

    // ---------- Relevo automático al retirar la cartera principal ----------

    private static AsignarCarteraGestorCaeCommandHandler Retirada(Escenario e) => new(
        new CurrentUserServicePorAmbito(e.ActorId, e.TenantOrigen, e.RolDeSesion), e.Roles, e.Cuentas, e.Catalogo, e.Transaccion, e.Bloqueo, e.Outbound);

    private static async Task RetirarAsync(Escenario e, Guid gestor)
    {
        e.Catalogo.CarterasUniversales.Add((Operador, gestor, new TenantEnCarteraDeGestor(Propietario, "Talleres Norte")));
        var resultado = await Retirada(e).Handle(new AsignarCarteraGestorCaeCommand(gestor, null, [Propietario]), default);
        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
    }

    [Fact]
    public async Task Retirar_la_cartera_principal_pasa_la_marca_al_Coordinador_CAE_de_esa_persona_emitiendole_cartera()
    {
        var e = new Escenario().ActorConRol("Administrador");

        await RetirarAsync(e, GestorA);

        e.Principal.Should().Be(Coordinador1);
        var emitida = e.Catalogo.CarterasVivas.Single(c => c.Cartera.UsuarioId == Coordinador1).Cartera;
        emitida.Rol.Should().Be("CoordinadorCae");
        emitida.PropietarioTenantId.Should().Be(Propietario);
        e.ConCartera.Should().BeEquivalentTo([GestorB, GestorC, Coordinador1], "las carteras de apoyo no se tocan");
        // El relevo va después del guardado del cierre y con el Tenant propietario como ámbito.
        e.Catalogo.CambiosDeMarca.Select(c => (c.Paso, c.TenantActivo)).Should().Equal(
            ("guardar", Propietario), ("relevar", Propietario), ("guardar", Propietario));
        e.Transaccion.Confirmadas.Should().Be(1);
        e.Bloqueo.Exclusivos.Should().Equal(GestorA);
        e.Bloqueo.Compartidos.Should().Equal([Coordinador1],
            "el relevo toma el candado compartido de quien va a recibir la marca antes de validar su cuenta");
    }

    /// <summary>
    /// D3 (DECISION_LOG 2026-11-19, punto 2, y 2026-11-20, punto 6, R2): retirar la cartera principal es una baja, y su
    /// relevo sigue permitido con Outbound cerrado para el Tenant beneficiario o, por analogía, para el Tenant de origen
    /// del Operador CAE externo: el Coordinador CAE recibe la marca y, si hace falta, una cartera nueva.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task D3_retirar_la_cartera_principal_releva_aunque_Outbound_este_cerrado(bool beneficiario, bool operador)
    {
        var e = new Escenario { Outbound = CerradoPara(beneficiario, operador) }.ActorConRol("Administrador");

        await RetirarAsync(e, GestorA);

        e.Principal.Should().Be(Coordinador1, "el relevo como consecuencia de una baja sigue permitido");
        e.Catalogo.CarterasVivas.Single(c => c.Cartera.UsuarioId == Coordinador1).Cartera.Rol.Should().Be("CoordinadorCae");
    }

    [Fact]
    public async Task Si_el_Coordinador_CAE_ya_tiene_cartera_bajo_la_operacion_se_marca_la_suya_y_no_se_emite_otra()
    {
        var e = new Escenario().ActorConRol("Administrador");
        e.Cartera(Coordinador1, rol: "CoordinadorCae");

        await RetirarAsync(e, GestorA);

        e.Principal.Should().Be(Coordinador1);
        e.Catalogo.CarterasVivas.Count(c => c.Cartera.UsuarioId == Coordinador1).Should().Be(1);
    }

    [Fact]
    public async Task Sin_Coordinador_CAE_la_operacion_queda_sin_principal()
    {
        var e = new Escenario().ActorConRol("Administrador");
        e.Cuenta(GestorA, "GestorCae", coordinador: null);

        await RetirarAsync(e, GestorA);

        e.Principal.Should().BeNull();
        e.Catalogo.CambiosDeMarca.Select(c => c.Paso).Should().NotContain("relevar");
        e.ConCartera.Should().BeEquivalentTo([GestorB, GestorC], "nadie hereda la marca ni recibe cartera");
    }

    [Theory]
    [InlineData(false, "CoordinadorCae")] // desactivado
    [InlineData(true, "GestorCae")]       // ya no es Coordinador CAE en Identity
    public async Task Un_Coordinador_CAE_desactivado_o_que_ya_no_lo_es_no_recibe_el_relevo(bool activa, string rol)
    {
        var e = new Escenario().ActorConRol("Administrador");
        e.Cuenta(Coordinador1, rol, null, activa);

        await RetirarAsync(e, GestorA);

        // Sin relevo posible se escala (D-7): queda un solo Coordinador CAE activo en el Operador CAE.
        e.Principal.Should().Be(Coordinador2);
        e.ConCartera.Should().NotContain(Coordinador1);
    }

    [Fact]
    public async Task Retirar_una_cartera_de_apoyo_no_releva_a_nadie()
    {
        var e = new Escenario().ActorConRol("Administrador");

        await RetirarAsync(e, GestorB);

        e.Principal.Should().Be(GestorA);
        e.Catalogo.CambiosDeMarca.Select(c => c.Paso).Should().NotContain("relevar");
        e.ConCartera.Should().NotContain(Coordinador1);
    }

    // ---------- Lectura ----------

    private static ObtenerPersonasConCarteraQueryHandler Lectura(Escenario e) => Lectura(
        e, new CurrentUserServicePorAmbito(e.ActorId, e.TenantOrigen, e.RolDeSesion));

    private static ObtenerPersonasConCarteraQueryHandler Lectura(Escenario e, Application.Common.ICurrentUserService sesion) => new(
        sesion, e.Roles, e.Catalogo, e.Outbound, new EquipoDesdeCuentas(e.Cuentas),
        new Integraciones.OperacionesEnMemoria(e.Operaciones, []), new TenantsQueryContextFalso());

    private static void OperacionOutbound(Escenario e, Guid propietario, bool delTenantEntero = true, Guid? operador = null)
    {
        var ahora = DateTime.UtcNow;
        e.Operaciones.Add(Domain.Operaciones.AsignacionOperacion.Externa(
            propietario, operador ?? Operador, Domain.Operaciones.ServicioCae.Outbound,
            delTenantEntero ? Domain.Operaciones.AmbitoAsignacion.Universal
                : Domain.Operaciones.AmbitoAsignacion.DeRelacionCliente(Guid.NewGuid()),
            ahora.AddDays(-1), null, ahora));
    }

    /// <summary>El equipo de un Coordinador CAE tal y como lo da Identity: los Gestores CAE que le reportan.</summary>
    private sealed class EquipoDesdeCuentas(DirectorioPorUsuario cuentas) : CaeManager.Application.Usuarios.IDirectorioEquipoCoordinador
    {
        public Task<IReadOnlyList<CaeManager.Application.Usuarios.MiembroDeEquipo>> ObtenerEquipoAsync(
            Guid coordinadorUsuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CaeManager.Application.Usuarios.MiembroDeEquipo>>(cuentas.Cuentas
                .Where(c => c.Value.CoordinadorUsuarioId == coordinadorUsuarioId && c.Value.RolEfectivo == "GestorCae")
                .Select(c => new CaeManager.Application.Usuarios.MiembroDeEquipo(c.Key, $"{c.Key:N}@prueba.test", "Gestor CAE", c.Value.Activa, false))
                .ToList());
    }

    private static readonly Guid OtroPropietario = Guid.Parse("7a1d0000-0000-0000-0000-0000000000c1");
    private static readonly Guid OperacionDelOtro = Guid.Parse("7a1d0000-0000-0000-0000-0000000000c2");

    /// <summary>
    /// Dos Tenants propietarios: «Talleres Norte» con las carteras de partida (GestorA principal, GestorB y GestorC de
    /// apoyo) y «Montajes del Sur», donde solo tiene cartera GestorC, del equipo de Coordinador2.
    /// </summary>
    private static Escenario ConDosTenants(Guid actor, string rol)
    {
        var e = new Escenario { ActorId = actor, RolDeSesion = rol };
        e.Catalogo.CarterasVivas.Add((Operador, new CarteraVivaDeOperacion(
            OperacionDelOtro, OtroPropietario, "Montajes del Sur", GestorC, "GestorCae", true, null)));
        return e;
    }

    // ---------- Recorte por Asignación de Cartera en la lectura (Outbound, DECISION_LOG 2026-11-30) ----------

    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    public async Task Administrador_y_Direccion_CAE_leen_todos_los_Tenants_que_opera_su_organizacion(string rol)
    {
        var e = ConDosTenants(Actor, rol).ActorConRol(rol);

        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(TodosLosTenantsOperados: true), default))
            .Select(o => o.TenantId).Should().BeEquivalentTo([Propietario, OtroPropietario]);
    }

    [Fact]
    public async Task El_Gestor_CAE_lee_solo_los_Tenants_de_su_cartera_viva_tambien_con_la_union_pedida()
    {
        var e = ConDosTenants(GestorA, "GestorCae");

        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(TodosLosTenantsOperados: true), default))
            .Select(o => o.TenantId).Should().Equal([Propietario], "la marca abre la union, no el recorte");
        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(OtroPropietario), default)).Should().BeEmpty(
            "nombrar un Tenant propietario fuera de su cartera no lo trae");

        var operacion = (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(Propietario), default)).Single();
        operacion.Apoyos.Select(a => a.UsuarioId).Should().BeEquivalentTo([GestorB, GestorC],
            "de un Tenant que alcanza ve a todas las personas con cartera viva");
    }

    [Fact]
    public async Task El_Gestor_CAE_fuera_de_cartera_no_lee_nada()
    {
        var fuera = Guid.NewGuid();
        var e = ConDosTenants(fuera, "GestorCae");
        e.Cuenta(fuera, "GestorCae", Coordinador1);

        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(TodosLosTenantsOperados: true), default)).Should().BeEmpty();
        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(Propietario), default)).Should().BeEmpty();
    }

    /// <summary>
    /// El Coordinador CAE conserva para leer el alcance de las carteras de su equipo (AlcanceDatosService en su Tenant
    /// de origen, decisión del 2026-10-20), y nunca el Tenant entero: Coordinador1 (GestorA y GestorB) no ve «Montajes del
    /// Sur», donde solo tiene cartera GestorC; Coordinador2 (GestorC) ve los dos.
    /// </summary>
    [Fact]
    public async Task El_Coordinador_CAE_lee_los_Tenants_de_la_cartera_viva_de_su_equipo_y_no_los_de_otro_equipo()
    {
        (await Lectura(ConDosTenants(Coordinador1, "CoordinadorCae"))
                .Handle(new ObtenerPersonasConCarteraQuery(TodosLosTenantsOperados: true), default))
            .Select(o => o.TenantId).Should().Equal([Propietario]);
        (await Lectura(ConDosTenants(Coordinador2, "CoordinadorCae"))
                .Handle(new ObtenerPersonasConCarteraQuery(TodosLosTenantsOperados: true), default))
            .Select(o => o.TenantId).Should().BeEquivalentTo([Propietario, OtroPropietario]);

        var sinEquipo = Guid.NewGuid();
        var e = ConDosTenants(sinEquipo, "CoordinadorCae");
        e.Cuenta(sinEquipo, "CoordinadorCae", null);
        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(TodosLosTenantsOperados: true), default)).Should().BeEmpty(
            "sin cartera propia ni de su equipo, ninguno");
        e.Cartera(sinEquipo, rol: "CoordinadorCae");
        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(TodosLosTenantsOperados: true), default))
            .Select(o => o.TenantId).Should().Equal([Propietario], "su cartera propia cuenta");
    }

    /// <summary>
    /// D3, R1 (DECISION_LOG 2026-11-20, punto 5): la lectura de la que sale el diálogo «Asignar empresas» dice, de una
    /// operación sin principal, si Outbound está cerrado para su Tenant beneficiario o para el Tenant de origen del
    /// Operador CAE externo, con la misma regla que el comando, para no ofrecer «Designar principal» donde se deniega.
    /// </summary>
    [Theory]
    [InlineData(true, false)]  // Tenant beneficiario cerrado
    [InlineData(false, true)]  // Tenant de origen del Operador CAE externo cerrado
    [InlineData(true, true)]   // los dos
    public async Task D3_la_lectura_no_deja_designar_sin_principal_con_Outbound_cerrado(bool beneficiario, bool operador)
    {
        var outbound = CerradoPara(beneficiario, operador);
        var e = SinPrincipal(outbound);

        var operacion = (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(Propietario), default))
            .Should().ContainSingle().Subject;

        operacion.Principal.Should().BeNull("control positivo del escenario");
        operacion.OutboundCerrado.Should().BeTrue();
        operacion.SePuedeDesignarPorOutbound.Should().BeFalse();
        outbound.Preguntados.Should().Equal(operador ? [Operador] : [Operador, Propietario],
            "el Tenant de origen primero y, solo si está abierto, el Tenant beneficiario");
        outbound.Ambitos.Should().OnlyContain(p => p.Preguntado == p.Ambito, "cada Tenant se lee con él como Tenant activo");

        (await e.Designar(GestorC)).Error.Codigo.Should().Be(ErroresLimiteTenantTec.OutboundCerrado.Codigo,
            "la lectura no ofrece lo que el comando deniega, y el comando lo deniega");
    }

    [Fact]
    public async Task D3_la_lectura_deja_designar_sin_principal_con_los_dos_abiertos()
    {
        var outbound = OutboundCerradoTenantTecFijo.Abierto();
        var e = SinPrincipal(outbound);

        var operacion = (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(Propietario), default))
            .Should().ContainSingle().Subject;

        operacion.Principal.Should().BeNull("control positivo del escenario");
        operacion.OutboundCerrado.Should().BeFalse();
        operacion.SePuedeDesignarPorOutbound.Should().BeTrue();
        outbound.Ambitos.Should().Equal((Operador, (Guid?)Operador), (Propietario, (Guid?)Propietario));
        (await e.Designar(GestorC)).EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task D3_la_lectura_deja_designar_con_principal_actual_aunque_Outbound_este_cerrado(bool beneficiario, bool operador)
    {
        var outbound = CerradoPara(beneficiario, operador);
        var e = new Escenario { Outbound = outbound }.ActorConRol("Administrador");

        var operacion = (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(Propietario), default))
            .Should().ContainSingle().Subject;

        operacion.Principal!.UsuarioId.Should().Be(GestorA, "control positivo del escenario");
        operacion.OutboundCerrado.Should().BeFalse("con principal designar sustituye y sigue permitido");
        operacion.SePuedeDesignarPorOutbound.Should().BeTrue();
        outbound.Preguntados.Should().BeEmpty("sin operaciones sin principal no se consulta ninguna línea Outbound");
    }

    /// <summary>
    /// D3, R1: con dos operaciones sin principal de Tenants beneficiarios distintos, la marca va por el Tenant de cada
    /// operación. Que haya otro Tenant beneficiario abierto no deja designar en el cerrado, ni al revés.
    /// </summary>
    [Fact]
    public async Task D3_la_lectura_marca_cada_operacion_sin_principal_por_su_propio_Tenant_beneficiario()
    {
        var otroPropietario = Guid.Parse("7a1d0000-0000-0000-0000-0000000000d3");
        var otraOperacion = Guid.Parse("7a1d0000-0000-0000-0000-0000000000d4");
        var outbound = new OutboundCerradoTenantTecFijo(t => t == Propietario);
        var e = SinPrincipal(outbound);
        e.Catalogo.CarterasVivas.Add((Operador, new CarteraVivaDeOperacion(
            otraOperacion, otroPropietario, "Montajes del Sur", GestorB, "GestorCae", false, null)));

        var operaciones = await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(TodosLosTenantsOperados: true), default);

        var cerrada = operaciones.Single(o => o.TenantId == Propietario);
        var abierta = operaciones.Single(o => o.TenantId == otroPropietario);
        cerrada.Principal.Should().BeNull("control positivo del escenario");
        abierta.Principal.Should().BeNull("control positivo del escenario");
        cerrada.SePuedeDesignarPorOutbound.Should().BeFalse();
        abierta.SePuedeDesignarPorOutbound.Should().BeTrue();
        outbound.Preguntados.Should().BeEquivalentTo([Operador, Propietario, otroPropietario]);
    }

    [Fact]
    public async Task La_lectura_da_por_operacion_quien_es_el_principal_y_quienes_de_apoyo()
    {
        var e = new Escenario { ActorId = GestorB, RolDeSesion = "GestorCae" };
        e.Catalogo.CarterasVivas.Add((Operador, new CarteraVivaDeOperacion(
            Operacion, Propietario, "Talleres Norte", Coordinador2, "GestorCae", false, new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc))));

        var operaciones = await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(Propietario), default);

        var operacion = operaciones.Should().ContainSingle().Subject;
        operacion.AsignacionOperacionId.Should().Be(Operacion);
        operacion.TenantId.Should().Be(Propietario);
        operacion.Principal!.UsuarioId.Should().Be(GestorA);
        operacion.Principal.Rol.Should().Be("GestorCae");
        operacion.Apoyos.Select(a => a.UsuarioId).Should().BeEquivalentTo([GestorB, GestorC, Coordinador2]);
        operacion.Apoyos.Single(a => a.UsuarioId == Coordinador2).VigenciaHasta.Should().NotBeNull();
    }

    /// <summary>
    /// Quien pinta a estas personas (la cabecera «Gestor CAE» de Empresas) usa su avatar: viaja
    /// con el nombre, y quien no eligió ninguno va sin él para que se pinten sus iniciales.
    /// </summary>
    [Fact]
    public async Task La_lectura_lleva_el_avatar_que_eligio_cada_persona_y_ninguno_para_quien_no_eligio()
    {
        var e = new Escenario { ActorId = GestorB, RolDeSesion = "GestorCae" };
        e.Roles.Avatares[GestorA] = "buho-ambar";
        e.Roles.Avatares[GestorC] = "zorro-azul";

        var operaciones = await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(Propietario), default);

        var operacion = operaciones.Should().ContainSingle().Subject;
        operacion.Principal!.UsuarioId.Should().Be(GestorA, "control positivo del escenario");
        operacion.Principal.Avatar.Should().Be("buho-ambar");
        operacion.Apoyos.Single(a => a.UsuarioId == GestorC).Avatar.Should().Be("zorro-azul");
        operacion.Apoyos.Single(a => a.UsuarioId == GestorB).Avatar.Should().BeNull();
    }

    // ---------- Opción B: Tenant operado entero (decisión de Chris del 2026-10-20) ----------

    /// <summary>
    /// Coordinador CAE y Consulta leen, sin Asignación de Cartera, los Tenants propietarios que su organización opera
    /// enteros en Outbound: «Talleres Norte» sí; «Montajes del Sur», sin operación del Tenant entero de este Operador CAE
    /// externo (solo la de otro), no. Nombrar «Montajes del Sur» no lo trae.
    /// </summary>
    [Theory]
    [InlineData("CoordinadorCae")]
    [InlineData("Consulta")]
    public async Task Coordinador_CAE_y_Consulta_leen_sin_cartera_los_Tenants_que_su_organizacion_opera_enteros(string rol)
    {
        var actor = Guid.NewGuid();
        var e = ConDosTenants(actor, rol).ActorConRol(rol);
        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(TodosLosTenantsOperados: true), default)).Should().BeEmpty(
            "control: sin cartera ni operacion del Tenant entero, ninguno");

        OperacionOutbound(e, Propietario);
        OperacionOutbound(e, OtroPropietario, operador: OtroOperador);

        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(TodosLosTenantsOperados: true), default))
            .Select(o => o.TenantId).Should().Equal([Propietario]);
        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(Propietario), default)).Should().ContainSingle()
            .Which.Principal!.UsuarioId.Should().Be(GestorA);
        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(OtroPropietario), default)).Should().BeEmpty();
    }

    /// <summary>Condición 1 de Outbound: una operación acotada no abre el Tenant entero a Coordinador CAE ni a Consulta.</summary>
    [Theory]
    [InlineData("CoordinadorCae")]
    [InlineData("Consulta")]
    public async Task Una_operacion_acotada_no_abre_el_Tenant_sin_cartera(string rol)
    {
        var actor = Guid.NewGuid();
        var e = ConDosTenants(actor, rol).ActorConRol(rol);
        OperacionOutbound(e, Propietario, delTenantEntero: false);

        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(TodosLosTenantsOperados: true), default)).Should().BeEmpty();
        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(Propietario), default)).Should().BeEmpty();
    }

    /// <summary>
    /// Condición 3 de Outbound: con operaciones acotadas en los dos Tenants, Coordinador1 ve el de la cartera de su
    /// equipo (GestorA y GestorB en «Talleres Norte») y nada más: no «Montajes del Sur», donde solo tiene cartera GestorC,
    /// de otro equipo.
    /// </summary>
    [Fact]
    public async Task El_Coordinador_CAE_en_operaciones_acotadas_lee_solo_su_cartera_y_la_de_su_equipo()
    {
        var e = ConDosTenants(Coordinador1, "CoordinadorCae");
        OperacionOutbound(e, Propietario, delTenantEntero: false);
        OperacionOutbound(e, OtroPropietario, delTenantEntero: false);

        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(TodosLosTenantsOperados: true), default))
            .Select(o => o.TenantId).Should().Equal([Propietario]);
        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(OtroPropietario), default)).Should().BeEmpty();
    }

    /// <summary>
    /// Al Gestor CAE no se le amplía nada: con su organización operando entero «Talleres Norte», fuera de cartera no lee
    /// nada; con cartera viva propia, sí (control positivo).
    /// </summary>
    [Fact]
    public async Task El_Gestor_CAE_fuera_de_cartera_no_lee_el_Tenant_operado_entero()
    {
        var fuera = Guid.NewGuid();
        var e = ConDosTenants(fuera, "GestorCae");
        e.Cuenta(fuera, "GestorCae", Coordinador1);
        OperacionOutbound(e, Propietario);

        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(TodosLosTenantsOperados: true), default)).Should().BeEmpty(
            "en Outbound la Asignacion de Cartera limita la autorizacion del Gestor CAE (DECISION_LOG 2026-11-30)");
        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(Propietario), default)).Should().BeEmpty();

        e.Cartera(fuera);
        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(Propietario), default)).Should().ContainSingle();
    }

    /// <summary>
    /// Condición 2 de Outbound: la regla de lectura no da a Consulta ninguna capacidad de escritura. Lee a quién responde
    /// de «Talleres Norte», operado entero, pero designar principal se le deniega y nada cambia.
    /// </summary>
    [Fact]
    public async Task Consulta_lee_el_Tenant_operado_entero_pero_no_designa_principal()
    {
        var e = new Escenario().ActorConRol("Consulta");
        OperacionOutbound(e, Propietario);

        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(Propietario), default)).Should().ContainSingle();

        (await e.Designar(GestorC)).Error.Should().Be(DesignarGestorCaePrincipalCommandHandler.SinAutoridad);
        e.NadaCambio();
    }

    [Theory]
    [InlineData("Cliente", true)]
    [InlineData("Administrador", false)] // de otro Operador CAE
    public async Task La_lectura_sale_vacia_para_quien_no_gestiona_o_no_es_de_ese_Operador_CAE(string rol, bool mismoOperador)
    {
        var e = new Escenario { TenantOrigen = mismoOperador ? Operador : OtroOperador, RolDeSesion = rol }.ActorConRol(rol);

        // Con la unión pedida y con el Tenant propietario: ninguna de las dos entradas abre la lectura sin el rol.
        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(TodosLosTenantsOperados: true), default)).Should().BeEmpty();
        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(Propietario), default)).Should().BeEmpty();
    }

    /// <summary>
    /// Fallo cerrado ante el nulo: sin Tenant propietario y sin pedir la unión, la lectura sale vacía también para un
    /// Administrador del Operador CAE con carteras vivas (control positivo: con la unión pedida, o con el Tenant, sí
    /// las ve). Sin usuario o sin Tenant de origen, vacía con cualquiera de las dos entradas.
    /// </summary>
    [Fact]
    public async Task La_lectura_sin_Tenant_y_sin_pedir_la_union_sale_vacia_y_sin_identidad_tambien()
    {
        var e = new Escenario().ActorConRol("Administrador");

        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(), default)).Should().BeEmpty(
            "olvidar el Tenant no devuelve todos los Tenants operados");
        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(null, TodosLosTenantsOperados: false), default)).Should().BeEmpty();
        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(TodosLosTenantsOperados: true), default)).Should().NotBeEmpty(
            "control positivo: la unión pedida de forma explícita sí llega");
        (await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(Propietario), default)).Should().NotBeEmpty();

        foreach (var sesion in new Application.Common.ICurrentUserService[]
                 {
                     new CurrentUserServicePorAmbito(null, e.TenantOrigen, "Administrador"),
                     new CurrentUserServicePorAmbito(e.ActorId, null, "Administrador"),
                 })
        {
            var sinIdentidad = Lectura(e, sesion);
            (await sinIdentidad.Handle(new ObtenerPersonasConCarteraQuery(TodosLosTenantsOperados: true), default)).Should().BeEmpty();
            (await sinIdentidad.Handle(new ObtenerPersonasConCarteraQuery(Propietario), default)).Should().BeEmpty();
        }
    }

    /// <summary>
    /// La lectura la decide el rol efectivo de la sesión en el Tenant de origen e Identity lo
    /// confirma: control positivo con sesión y cuenta de Gestor CAE, y vacía con la sesión limitada
    /// a Consulta, con el rol solo en otro Tenant, sin rol de negocio (Sesión Privilegiada de
    /// Soporte TALVEG) o desde el Tenant de TALVEG sin Sesión Privilegiada.
    /// </summary>
    [Theory]
    [InlineData("GestorCae", "GestorCae", "operador", true)]
    [InlineData("Consulta", "DireccionCae", "operador", false)]
    [InlineData("DireccionCae", "DireccionCae", "otro-tenant", false)]
    [InlineData(null, "Administrador", "operador", false)]
    [InlineData("Administrador", "Administrador", "talveg", false)]
    public async Task La_lectura_sigue_el_rol_efectivo_de_la_sesion_en_origen_confirmado_en_Identity(
        string? rolDeSesion, string rolEnIdentity, string dondeTieneElRol, bool ve)
    {
        var origen = dondeTieneElRol == "talveg" ? TenantTalveg : Operador;
        var e = new Escenario { TenantOrigen = origen, RolDeSesion = rolDeSesion };
        e.Roles.Asignar(Actor, dondeTieneElRol == "otro-tenant" ? OtroOperador : origen, rolEnIdentity);
        // Con cartera viva propia, para que al Gestor CAE no lo vacíe el recorte por cartera: aquí se prueba el rol. Y con
        // el Tenant operado entero: la sesión limitada a Consulta tampoco lo lee por esa vía, porque Identity no la confirma.
        e.Cartera(Actor);
        OperacionOutbound(e, Propietario);

        var operaciones = await Lectura(e).Handle(new ObtenerPersonasConCarteraQuery(TodosLosTenantsOperados: true), default);

        if (ve)
            operaciones.Should().ContainSingle().Which.Principal!.UsuarioId.Should().Be(GestorA);
        else
            operaciones.Should().BeEmpty();
    }
}
