using System.Collections;
using System.Linq.Expressions;
using System.Security.Claims;
using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Web.Tests;

public partial class LoginLocalEnAsignacionDelegadaTests
{
    [Theory]
    [InlineData(Roles.GestorCae, Roles.GestorCae, false)]
    [InlineData(Roles.GestorCae, Roles.GestorCae, true)]
    [InlineData(Roles.CoordinadorCae, Roles.GestorCae, true)]
    [InlineData(Roles.GestorCae, Roles.CoordinadorCae, false)]
    [InlineData(Roles.GestorCae, Roles.CoordinadorCae, true)]
    [InlineData(Roles.CoordinadorCae, Roles.Consulta, false)]
    public async Task El_login_local_heredado_conserva_el_ambito_efectivo_del_rol_de_la_asignacion(
        string rolOrigen, string rolAsignado, bool conCartera)
    {
        var clienteEmpresarialId = Guid.NewGuid();
        foreach (var esSso in new[] { true, false })
        {
            using var escenario = await Escenario.CrearAsync(rolOrigen, rolAsignado, esSso: esSso);
            await escenario.AplicarMiddlewareAsync();
            var tenantActual = new TenantActualAmbiental { TenantId = escenario.TenantVisitado };
            var usuarioConCartera = rolAsignado == Roles.CoordinadorCae ? Guid.NewGuid() : escenario.Usuario;
            var ahora = DateTime.UtcNow;
            var operacion = AsignacionOperacion.Externa(escenario.TenantVisitado, escenario.TenantOrigen,
                ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(clienteEmpresarialId), ahora.AddHours(-1), null, ahora);
            var carteras = conCartera
                ? new[] { AsignacionCartera.Externa(operacion, usuarioConCartera, Roles.GestorCae,
                    AmbitoAsignacion.Universal, ahora.AddHours(-1), null, ahora) }
                : [];
            // El Coordinador CAE hereda la cartera de su equipo; no tiene cartera propia.
            var usuarios = new[] { new ApplicationUser { Id = usuarioConCartera,
                CoordinadorUsuarioId = rolAsignado == Roles.CoordinadorCae ? escenario.Usuario : null } };
            await using var db = new ContextoDeCarteras(escenario, tenantActual, conCartera ? [operacion] : [], carteras, usuarios);
            var alcance = new AlcanceDatosService(db, escenario.Servicio, tenantActual, new SesionPrivilegiadaAusente());

            (await escenario.Servicio.ObtenerRolEfectivoAsync()).Should().Be(esSso ? rolAsignado : Roles.Consulta);
            var accesoTotalEsperado = rolAsignado == Roles.Consulta;
            (await alcance.TieneAccesoTotalAsync()).Should().Be(accesoTotalEsperado,
                "el login local debe ver los mismos datos que SSO con esta asignación heredada");
            var visibles = await alcance.ObtenerClienteIdsVisiblesAsync();
            if (accesoTotalEsperado) visibles.Should().BeNull();
            else visibles.Should().Equal(conCartera ? [clienteEmpresarialId] : []);
        }
    }

    /// <summary>
    /// El bloqueo del acceso retiene el equipo de la cuenta que lo tomó. Dentro del marco, el ámbito efectivo de esa cuenta
    /// se acota a lo retenido; el de otro Coordinador CAE que se resuelva en el mismo flujo conserva su equipo entero.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_equipo_bloqueado_solo_acota_a_la_cuenta_que_tomo_el_bloqueo(bool loTomoOtraCuenta)
    {
        var clienteEmpresarialId = Guid.NewGuid();
        using var escenario = await Escenario.CrearAsync(Roles.GestorCae, Roles.CoordinadorCae, esSso: true);
        await escenario.AplicarMiddlewareAsync();
        var tenantActual = new TenantActualAmbiental { TenantId = escenario.TenantVisitado };
        var gestorDelEquipo = Guid.NewGuid();
        var ahora = DateTime.UtcNow;
        var operacion = AsignacionOperacion.Externa(escenario.TenantVisitado, escenario.TenantOrigen,
            ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(clienteEmpresarialId), ahora.AddHours(-1), null, ahora);
        var cartera = AsignacionCartera.Externa(operacion, gestorDelEquipo, Roles.GestorCae,
            AmbitoAsignacion.Universal, ahora.AddHours(-1), null, ahora);
        await using var db = new ContextoDeCarteras(escenario, tenantActual, [operacion], [cartera],
            [new ApplicationUser { Id = gestorDelEquipo, CoordinadorUsuarioId = escenario.Usuario }]);
        var alcance = new AlcanceDatosService(db, escenario.Servicio, tenantActual, new SesionPrivilegiadaAusente());
        // El Gestor CAE del equipo no está entre las cuentas retenidas.
        var equipo = new EquipoBloqueado(loTomoOtraCuenta ? Guid.NewGuid() : escenario.Usuario, new HashSet<Guid>());

        using (AmbitoEquipoBloqueado.Fijar(equipo))
            (await alcance.ObtenerClienteIdsVisiblesAsync()).Should().Equal(loTomoOtraCuenta ? [clienteEmpresarialId] : []);

        equipo.HayIncorporaciones.Should().Be(!loTomoOtraCuenta);
    }

    [Theory]
    [InlineData(Roles.Cliente)]
    [InlineData("")]
    public async Task Un_techo_distinto_de_Consulta_no_da_rol_en_la_asignacion_heredada_Consulta(string rolOrigen)
    {
        using var escenario = await Escenario.CrearAsync(rolOrigen, Roles.Consulta);

        (await escenario.Servicio.ObtenerRolEfectivoAsync()).Should().BeNull();
        await escenario.AplicarMiddlewareAsync();
        escenario.Contexto.User.FindAll(System.Security.Claims.ClaimTypes.Role).Should().BeEmpty();
        var tenantActual = new TenantActualAmbiental { TenantId = escenario.TenantVisitado };
        await using var db = new ContextoDeCarteras(escenario, tenantActual, [], [], []);
        var alcance = new AlcanceDatosService(db, escenario.Servicio, tenantActual, new SesionPrivilegiadaAusente());
        (await alcance.TieneAccesoTotalAsync()).Should().BeFalse();
        (await alcance.ObtenerClienteIdsVisiblesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task El_rol_de_asignacion_heredada_se_revalida_en_cada_Tenant_propietario()
    {
        using var escenario = await Escenario.CrearAsync(Roles.GestorCae, Roles.CoordinadorCae);
        await escenario.AplicarMiddlewareAsync();

        (await escenario.Servicio.ObtenerRolDeAsignacionHeredadaAsync()).Should().Be(Roles.CoordinadorCae);
        using (AmbitoTenantExplicito.Establecer(escenario.TenantOrigen))
            (await escenario.Servicio.ObtenerRolDeAsignacionHeredadaAsync()).Should().BeNull();
        using (AmbitoTenantExplicito.Establecer(Guid.NewGuid()))
            (await escenario.Servicio.ObtenerRolDeAsignacionHeredadaAsync()).Should().BeNull();
        using (AmbitoTenantExplicito.Establecer(escenario.TenantVisitado))
            (await escenario.Servicio.ObtenerRolDeAsignacionHeredadaAsync()).Should().Be(Roles.CoordinadorCae);
        escenario.Asignaciones.Clear();
        (await escenario.Servicio.ObtenerRolDeAsignacionHeredadaAsync()).Should().BeNull();
    }

    /// <summary>
    /// D-6 b (§ 4.3, M1): con la marca «sin vía heredada» que abre la vista unificada de Comunicaciones
    /// (<see cref="AmbitoSinViaHeredada"/>), el mismo ámbito explícito sobre el mismo Tenant beneficiario ya no cae a la
    /// delegación heredada: ni rol efectivo, ni rol heredado para el alcance, ni señal de Asignación de Operación. Al
    /// cerrar la marca, todo vuelve a ser como antes: el fan-out de Mi trabajo no cambia.
    /// </summary>
    [Fact]
    public async Task Con_la_marca_sin_via_heredada_el_ambito_no_cae_a_la_delegacion_heredada()
    {
        using var escenario = await Escenario.CrearAsync(Roles.GestorCae, Roles.CoordinadorCae, esSso: true);
        await escenario.AplicarMiddlewareAsync();

        using (AmbitoTenantExplicito.Establecer(escenario.TenantVisitado))
        {
            (await escenario.Servicio.ObtenerRolEfectivoAsync()).Should().Be(Roles.CoordinadorCae,
                "control: sin la marca, la delegación heredada da rol en el ámbito");
            using (MarcarSinViaHeredada())
            {
                (await escenario.Servicio.ObtenerRolEfectivoAsync()).Should().BeNull();
                (await escenario.Servicio.ObtenerRolDeAsignacionHeredadaAsync()).Should().BeNull();
                (await escenario.Servicio.OperaPorAsignacionDeOperacionAsync()).Should().BeFalse();
            }
            AmbitoSinViaHeredada.Activo.Should().BeFalse();
            (await escenario.Servicio.ObtenerRolEfectivoAsync()).Should().Be(Roles.CoordinadorCae);
        }
    }

    /// <summary>
    /// D-6 b (§ 4.3, M1): el alcance memoizado con la vía heredada en un ámbito explícito (el fan-out de Mi trabajo) no
    /// se reutiliza dentro de la marca «sin vía heredada» sobre el mismo Tenant (<c>AlcanceDatosService.ClaveTenant</c>):
    /// dentro, el alcance se vuelve a calcular y sale cerrado.
    /// </summary>
    [Fact]
    public async Task El_alcance_memoizado_con_la_heredada_no_vale_dentro_de_la_marca_sin_via_heredada()
    {
        using var escenario = await Escenario.CrearAsync(Roles.CoordinadorCae, Roles.Consulta, esSso: true);
        await escenario.AplicarMiddlewareAsync();
        var tenantActual = new TenantActualAmbiental { TenantId = escenario.TenantVisitado };
        await using var db = new ContextoDeCarteras(escenario, tenantActual, [], [], []);
        var alcance = new AlcanceDatosService(db, escenario.Servicio, tenantActual, new SesionPrivilegiadaAusente());

        using (AmbitoTenantExplicito.Establecer(escenario.TenantVisitado))
        {
            (await alcance.TieneAccesoTotalAsync()).Should().BeTrue(
                "control: sin la marca, la asignación heredada de Consulta da acceso total y queda memoizado");
            using (MarcarSinViaHeredada())
            {
                (await alcance.TieneAccesoTotalAsync()).Should().BeFalse();
                (await alcance.ObtenerClienteIdsVisiblesAsync()).Should().BeEmpty();
            }
            (await alcance.TieneAccesoTotalAsync()).Should().BeTrue("fuera de la marca, la entrada de antes sigue valiendo");
        }
    }

    /// <summary>
    /// Dentro de la instantánea de <c>LecturaConVisibilidad</c> el rol se lee una vez por contexto: la revocación confirmada
    /// a mitad no la ve esa lectura (es la misma foto) y sí la siguiente. Cambiar de Tenant o abrir la marca «sin vía heredada»
    /// se resuelve aparte, así que la memoria no lleva el rol de un contexto a otro.
    /// </summary>
    [Fact]
    public async Task Dentro_de_la_instantanea_el_rol_se_recuerda_por_contexto_y_fuera_se_revalida()
    {
        using var escenario = await Escenario.CrearAsync(Roles.GestorCae, Roles.CoordinadorCae, esSso: true);
        await escenario.AplicarMiddlewareAsync();

        using (AbrirInstantanea())
        using (AmbitoTenantExplicito.Establecer(escenario.TenantVisitado))
        {
            (await escenario.Servicio.ObtenerRolEfectivoAsync()).Should().Be(Roles.CoordinadorCae);
            escenario.Asignaciones.Clear();
            (await escenario.Servicio.ObtenerRolEfectivoAsync()).Should().Be(Roles.CoordinadorCae, "es la misma foto");

            using (MarcarSinViaHeredada())
                (await escenario.Servicio.ObtenerRolEfectivoAsync()).Should().BeNull("la marca es otro contexto");
            using (AmbitoTenantExplicito.Establecer(Guid.NewGuid()))
                (await escenario.Servicio.ObtenerRolEfectivoAsync()).Should().BeNull("otro Tenant es otro contexto");
            using (AbrirInstantanea())
                (await escenario.Servicio.ObtenerRolEfectivoAsync()).Should().BeNull("otra instantánea empieza vacía");
        }

        using (AmbitoTenantExplicito.Establecer(escenario.TenantVisitado))
            (await escenario.Servicio.ObtenerRolEfectivoAsync()).Should().BeNull("fuera se vuelve a leer la base");
    }

    /// <summary>
    /// La clave de la instantánea lleva el Tenant seleccionado: si la selección se retira a mitad (la revalidación del circuito),
    /// el rol de la asignación en el Tenant beneficiario no se sirve para el Tenant de origen.
    /// </summary>
    [Fact]
    public async Task Dentro_de_la_instantanea_retirar_la_seleccion_no_conserva_el_rol_del_Tenant_seleccionado()
    {
        using var escenario = await Escenario.CrearAsync(Roles.GestorCae, Roles.CoordinadorCae, esSso: true);

        using (AbrirInstantanea())
        {
            (await escenario.Servicio.ObtenerRolEfectivoAsync()).Should().Be(Roles.CoordinadorCae);
            escenario.Seleccion.Invalidar();
            (await escenario.Servicio.ObtenerRolEfectivoAsync()).Should().Be(Roles.GestorCae, "es el rol de la sesión en su Tenant de origen");
            (await escenario.Servicio.ObtenerRolDeAsignacionHeredadaAsync()).Should().BeNull();
        }
    }

    /// <summary>La clave lleva a quien pregunta: el rol recordado de una persona no se sirve a otra con la misma selección.</summary>
    [Fact]
    public async Task Dentro_de_la_instantanea_otro_usuario_no_recibe_el_rol_recordado()
    {
        using var escenario = await Escenario.CrearAsync(Roles.GestorCae, Roles.CoordinadorCae, esSso: true);

        using (AbrirInstantanea())
        {
            (await escenario.Servicio.ObtenerRolEfectivoAsync()).Should().Be(Roles.CoordinadorCae);

            var claims = escenario.Circuito.Principal.Claims.Where(c => c.Type != ClaimTypes.NameIdentifier)
                .Append(new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()));
            escenario.Circuito.Principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "Prueba"));

            (await escenario.Servicio.ObtenerRolEfectivoAsync()).Should().BeNull("la otra persona no tiene asignación en ese Tenant");
        }
    }

    /// <summary>La clave lleva la Asignación de Operación: con otra sobre el mismo Tenant beneficiario, el rol se resuelve de nuevo.</summary>
    [Fact]
    public async Task Dentro_de_la_instantanea_otra_Asignacion_de_Operacion_del_mismo_Tenant_se_resuelve_aparte()
    {
        using var escenario = await Escenario.CrearAsync(Roles.GestorCae, Roles.GestorCae, esSso: true, porOperacion: true, conCartera: true);

        using (AbrirInstantanea())
        {
            (await escenario.Servicio.ObtenerRolEfectivoAsync()).Should().Be(Roles.GestorCae);
            escenario.Seleccion.FijarDesdeExtension(escenario.TenantVisitado, Guid.NewGuid());
            (await escenario.Servicio.ObtenerRolEfectivoAsync()).Should().BeNull("esa Asignación de Operación no existe");
        }
    }

    /// <summary>
    /// La clave lleva la Sesión Privilegiada: la respuesta «sin rol» de la sesión no se confunde con la del contexto de negocio.
    /// Dentro de un ámbito explícito la clave no lleva el Tenant ni la Asignación de Operación seleccionados, así que entre las dos
    /// preguntas solo cambia la Sesión Privilegiada.
    /// </summary>
    [Fact]
    public async Task Dentro_de_la_instantanea_la_Sesion_Privilegiada_se_resuelve_aparte()
    {
        using var escenario = await Escenario.CrearAsync(Roles.GestorCae, Roles.CoordinadorCae, esSso: true, privilegiada: true);

        using (AbrirInstantanea())
        using (AmbitoTenantExplicito.Establecer(escenario.TenantVisitado))
        {
            escenario.Seleccion.SesionPrivilegiadaIdSeleccionada.Should().NotBeNull("el escenario parte de una Sesión Privilegiada");
            (await escenario.Servicio.ObtenerRolEfectivoAsync()).Should().BeNull("una Sesión Privilegiada no tiene rol de negocio");
            escenario.Seleccion.FijarDesdeExtension(escenario.TenantVisitado, escenario.Operacion.Id);
            (await escenario.Servicio.ObtenerRolEfectivoAsync()).Should().Be(Roles.CoordinadorCae);
        }
    }

    private static IDisposable AbrirInstantanea() =>
        (IDisposable)typeof(RolDentroDeLaInstantanea)
            .GetMethod("Abrir", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(null, null)!;

    /// <summary><c>AmbitoSinViaHeredada.Marcar</c> es <c>internal</c> a Application; el test la abre por reflexión.</summary>
    private static IDisposable MarcarSinViaHeredada() =>
        (IDisposable)typeof(AmbitoSinViaHeredada)
            .GetMethod("Marcar", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(null, null)!;

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task El_rol_de_asignacion_heredada_no_se_expone_por_Operacion_ni_Sesion_Privilegiada(
        bool porOperacion, bool privilegiada)
    {
        using var escenario = await Escenario.CrearAsync(Roles.CoordinadorCae, Roles.GestorCae,
            porOperacion: porOperacion, privilegiada: privilegiada);

        (await escenario.Servicio.ObtenerRolDeAsignacionHeredadaAsync()).Should().BeNull();
    }

    /// <summary>
    /// Revisión de seguridad 2026-10-23, Z1-3. La FK compuesta de AsignacionesCartera impide en
    /// PostgreSQL una cartera del Tenant visitado bajo una Asignación de Operación de otro Tenant
    /// propietario; este contexto sin base de datos no la aplica, que es justo lo que permite probar
    /// que la consulta falla en cerrado por sí misma si esa fila mal formada existiera.
    /// </summary>
    [Fact]
    public async Task La_cartera_no_concede_el_ambito_de_una_Operacion_de_otro_Tenant_propietario()
    {
        using var escenario = await Escenario.CrearAsync(Roles.GestorCae, Roles.GestorCae);
        await escenario.AplicarMiddlewareAsync();
        var tenantActual = new TenantActualAmbiental { TenantId = escenario.TenantVisitado };
        var ahora = DateTime.UtcNow;
        var clientePropio = Guid.NewGuid();
        var clienteDeOtroTenant = Guid.NewGuid();
        var operacionPropia = AsignacionOperacion.Externa(escenario.TenantVisitado, escenario.TenantOrigen,
            ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(clientePropio), ahora.AddHours(-1), null, ahora);
        // Misma posición (Operador CAE de origen, vigente), pero el Tenant propietario es otro.
        var operacionDeOtroTenant = AsignacionOperacion.Externa(Guid.NewGuid(), escenario.TenantOrigen,
            ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(clienteDeOtroTenant), ahora.AddHours(-1), null, ahora);
        var cartera = AsignacionCartera.Externa(operacionPropia, escenario.Usuario, Roles.GestorCae,
            AmbitoAsignacion.Universal, ahora.AddHours(-1), null, ahora);
        var usuarios = new[] { new ApplicationUser { Id = escenario.Usuario } };
        // Las dos operaciones nacen de la DelegacionTenant de su par y siguen amparadas: lo único que niega el
        // segundo caso es que la Operación sea de otro Tenant propietario, no la procedencia.
        DelegacionTenant[] delegaciones =
        [
            AmpararDelPar(escenario.TenantOrigen, escenario.TenantVisitado, [operacionPropia]),
            AmpararDelPar(escenario.TenantOrigen, operacionDeOtroTenant.PropietarioTenantId, [operacionDeOtroTenant]),
        ];

        // Control: la cartera bien formada sí concede el ámbito de su Operación.
        await using (var db = new ContextoDeCarteras(escenario, tenantActual, [operacionPropia, operacionDeOtroTenant], [cartera], usuarios, null, delegaciones))
        {
            var alcance = new AlcanceDatosService(db, escenario.Servicio, tenantActual, new SesionPrivilegiadaAusente());
            (await alcance.ObtenerClienteIdsVisiblesAsync()).Should().Equal(clientePropio);
        }

        // La misma cartera, apuntando a la Operación de otro Tenant propietario: no concede nada.
        typeof(AsignacionCartera).GetProperty(nameof(AsignacionCartera.AsignacionOperacionId))!
            .SetValue(cartera, operacionDeOtroTenant.Id);
        await using (var db = new ContextoDeCarteras(escenario, tenantActual, [operacionPropia, operacionDeOtroTenant], [cartera], usuarios, null, delegaciones))
        {
            var alcance = new AlcanceDatosService(db, escenario.Servicio, tenantActual, new SesionPrivilegiadaAusente());
            (await alcance.ObtenerClienteIdsVisiblesAsync()).Should().BeEmpty(
                "una Asignación de Operación de otro Tenant propietario no ampara una cartera del Tenant en el que se opera");
        }
    }

    /// <summary>
    /// Decisión de Chris del 2026-11-14 (opción A en la PR #2223): una Asignación de Operación Outbound
    /// externa solo autoriza mientras la DelegacionTenant de Operador CAE externo del mismo par siga
    /// activa y sin caducar. La operación acotada no lleva la caducidad de la delegación como fin y su
    /// cierre puede no haber llegado (job de expiración, siguiente arranque, ranura anterior): el lector
    /// falla cerrado por sí mismo. El control, con la delegación vigente, sí concede. Desde la procedencia
    /// (AmparoDeOrigen), la delegación tiene que ser además la de origen de la operación y no haberse revocado
    /// desde que nació: la «reactivada» no repone la operación.
    /// </summary>
    [Theory]
    [InlineData("vigente", true)]
    [InlineData("desactivada", false)]
    [InlineData("reactivada", false)]
    [InlineData("caducada", false)]
    [InlineData("de otro Operador CAE externo", false)]
    [InlineData("de Soporte TALVEG", false)]
    [InlineData("ninguna", false)]
    // Revisión puente de la ronda 5 de la PR #2237: la operación nació sin origen (la ranura de la expansión) y el par
    // tiene una delegación activa y vigente. Falla cerrado: la del par no sustituye a la de origen.
    [InlineData("sin origen, con la del par vigente", false)]
    public async Task La_cartera_externa_Outbound_solo_concede_con_la_delegacion_del_par_vigente(string delegacion, bool concede)
    {
        using var escenario = await Escenario.CrearAsync(Roles.GestorCae, Roles.GestorCae);
        await escenario.AplicarMiddlewareAsync();
        var tenantActual = new TenantActualAmbiental { TenantId = escenario.TenantVisitado };
        var ahora = DateTime.UtcNow;
        var clienteEmpresarialId = Guid.NewGuid();
        var operacion = AsignacionOperacion.Externa(escenario.TenantVisitado, escenario.TenantOrigen,
            ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(clienteEmpresarialId), ahora.AddHours(-1), null, ahora);
        var cartera = AsignacionCartera.Externa(operacion, escenario.Usuario, Roles.GestorCae,
            AmbitoAsignacion.Universal, ahora.AddHours(-1), null, ahora);
        var usuarios = new[] { new ApplicationUser { Id = escenario.Usuario } };

        var fila = delegacion switch
        {
            "de otro Operador CAE externo" => new DelegacionTenant(Guid.NewGuid(), escenario.TenantVisitado),
            "de Soporte TALVEG" => DelegacionTenant.ParaSoporte(escenario.TenantOrigen, escenario.TenantVisitado),
            _ => new DelegacionTenant(escenario.TenantOrigen, escenario.TenantVisitado),
        };
        if (delegacion == "de Soporte TALVEG") fila.ActivarParaSoporte("Incidencia de prueba", ahora.AddHours(1), ahora);
        if (delegacion is "de otro Operador CAE externo" or "de Soporte TALVEG")
        {
            // FijarOrigen rechaza un origen de otro par o de otro propósito: se fuerza la fila mal formada para
            // probar que el predicado de los lectores (AmparoDeOrigen) falla cerrado por esa cláusula sola, con la
            // delegación activa, sin caducar y con el mismo contador.
            typeof(AsignacionOperacion).GetProperty(nameof(AsignacionOperacion.OrigenId))!.SetValue(operacion, fila.Id);
            typeof(AsignacionOperacion).GetProperty(nameof(AsignacionOperacion.RevocacionesDelOrigen))!
                .SetValue(operacion, fila.Revocaciones);
        }
        else if (delegacion != "sin origen, con la del par vigente") operacion.FijarOrigen(fila);
        if (delegacion is "desactivada" or "reactivada") fila.Desactivar();
        if (delegacion == "reactivada") fila.Reactivar();
        if (delegacion == "caducada")
            typeof(DelegacionTenant).GetProperty(nameof(DelegacionTenant.ExpiraEnUtc))!.SetValue(fila, ahora.AddMinutes(-1));
        DelegacionTenant[] delegaciones = delegacion == "ninguna" ? [] : [fila];

        await using var db = new ContextoDeCarteras(escenario, tenantActual, [operacion], [cartera], usuarios, null, delegaciones);
        var alcance = new AlcanceDatosService(db, escenario.Servicio, tenantActual, new SesionPrivilegiadaAusente());

        var visibles = await alcance.ObtenerClienteIdsVisiblesAsync();
        if (concede) visibles.Should().Equal(clienteEmpresarialId);
        else visibles.Should().BeEmpty($"una delegación {delegacion} no sostiene la Asignación de Operación Outbound");
    }

    /// <summary>
    /// Hallazgo de Codex sobre B-02a: un Gestor CAE con una Asignación de Cartera bajo una Asignación de Operación
    /// Outbound acotada a un Cliente empresarial y otra bajo una Inbound del Tenant entero, del mismo Operador CAE y
    /// Tenant propietario. El alcance de datos de Outbound es solo ese Cliente empresarial: la Inbound no lo convierte
    /// en el Tenant entero. Con la opción A de la PR #2223, la Operación Outbound externa solo concede con la
    /// DelegacionTenant de Operador CAE externo del par vigente, que ContextoDeCarteras siembra por omisión.
    /// </summary>
    [Fact]
    public async Task Una_cartera_bajo_una_Operacion_Inbound_entera_no_amplia_el_alcance_de_Outbound()
    {
        using var escenario = await Escenario.CrearAsync(Roles.GestorCae, Roles.GestorCae);
        await escenario.AplicarMiddlewareAsync();
        var tenantActual = new TenantActualAmbiental { TenantId = escenario.TenantVisitado };
        var ahora = DateTime.UtcNow;
        var clientePropio = Guid.NewGuid();
        var outboundAcotada = AsignacionOperacion.Externa(escenario.TenantVisitado, escenario.TenantOrigen,
            ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(clientePropio), ahora.AddHours(-1), null, ahora);
        var inboundEntera = AsignacionOperacion.Externa(escenario.TenantVisitado, escenario.TenantOrigen,
            ServicioCae.Inbound, AmbitoAsignacion.Universal, ahora.AddHours(-1), null, ahora);
        AsignacionCartera Cartera(AsignacionOperacion operacion) => AsignacionCartera.Externa(operacion, escenario.Usuario,
            Roles.GestorCae, AmbitoAsignacion.Universal, ahora.AddHours(-1), null, ahora);
        var usuarios = new[] { new ApplicationUser { Id = escenario.Usuario } };

        await using var db = new ContextoDeCarteras(escenario, tenantActual, [outboundAcotada, inboundEntera],
            [Cartera(outboundAcotada), Cartera(inboundEntera)], usuarios);
        var alcance = new AlcanceDatosService(db, escenario.Servicio, tenantActual, new SesionPrivilegiadaAusente());

        (await alcance.AlcanzaElTenantEnteroAsync()).Should().BeFalse(
            "la cartera bajo la Operación Inbound del Tenant entero no da el Tenant entero en Outbound");
        (await alcance.ObtenerClienteIdsVisiblesAsync()).Should().Equal(clientePropio);
    }

    /// <summary>
    /// «Solo Inbound» (decisión de Chris del 2026-11-30): Q25 vale solo para la línea Inbound, y en Outbound la Asignación de
    /// Cartera sigue limitando la autorización. Un Gestor CAE que entra por la vía de Operación con papel Outbound, con su
    /// cartera bajo una Asignación de Operación Outbound acotada a un Cliente empresarial, no ve otro Cliente empresarial del
    /// Tenant beneficiario, aunque su Operador CAE tenga otra Asignación de Operación Outbound acotada a ese otro Cliente
    /// empresarial sin cartera suya. Fija que tocar el servicio compartido para Inbound (PR-2 y PR-3 de Q25), por ejemplo dando
    /// el Tenant entero al Gestor CAE que opera por Asignación de Operación, no amplía Outbound.
    /// </summary>
    [Fact]
    public async Task Con_papel_Outbound_el_Gestor_CAE_con_cartera_acotada_no_ve_Clientes_empresariales_fuera_de_su_cartera()
    {
        var deSuCartera = Guid.NewGuid();
        var fueraDeSuCartera = Guid.NewGuid();
        using var escenario = await Escenario.CrearAsync(Roles.GestorCae, Roles.GestorCae, esSso: true, porOperacion: true,
            conCartera: true, ambitoOperacion: AmbitoAsignacion.DeRelacionCliente(deSuCartera));
        await escenario.AplicarMiddlewareAsync();
        (await escenario.Servicio.ObtenerPapelActivoAsync()).Should().Be(PapelActivo.Outbound);
        (await escenario.Servicio.OperaPorAsignacionDeOperacionAsync()).Should().BeTrue();

        var tenantActual = new TenantActualAmbiental { TenantId = escenario.TenantVisitado };
        var ahora = DateTime.UtcNow;
        var suOperacion = escenario.Operacion;
        var otraOperacion = AsignacionOperacion.Externa(escenario.TenantVisitado, escenario.TenantOrigen,
            ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(fueraDeSuCartera), ahora.AddHours(-1), null, ahora);
        otraOperacion.FijarOrigen(escenario.DelegacionDelPar);
        var suCartera = AsignacionCartera.Externa(suOperacion, escenario.Usuario,
            Roles.GestorCae, AmbitoAsignacion.Universal, ahora.AddHours(-1), null, ahora);
        var usuarios = new[] { new ApplicationUser { Id = escenario.Usuario } };

        // Las dos operaciones nacen de la misma DelegacionTenant del par, la que ampara la selección del escenario.
        await using var db = new ContextoDeCarteras(escenario, tenantActual, [suOperacion, otraOperacion], [suCartera], usuarios,
            null, [escenario.DelegacionDelPar]);
        var alcance = new AlcanceDatosService(db, escenario.Servicio, tenantActual, new SesionPrivilegiadaAusente());

        (await alcance.TieneAccesoTotalAsync()).Should().BeFalse();
        (await alcance.AlcanzaElTenantEnteroAsync()).Should().BeFalse(
            "en Outbound la Asignación de Cartera bajo una operación acotada no da el Tenant entero");
        (await alcance.ObtenerClienteIdsVisiblesAsync()).Should().Equal(
            [deSuCartera], "la otra operación Outbound del mismo Operador CAE, sin cartera suya, no le abre su Cliente empresarial");
    }

    /// <summary>
    /// Revisión de seguridad 2026-10-23, Z1-5: una conexión que no se puede leer no es visible
    /// (antes, «sin fila» se confundía con «buzón general» y devolvía true). Este contexto no aplica
    /// el filtro global de Tenant ni de borrado lógico: el caso de otro Tenant o eliminada llega al
    /// servicio como «sin fila» por ese filtro, que aquí se representa con un Id inexistente. Los tres casos con fila
    /// fijan que el arreglo no rompe los buzones generales ni el personal propio.
    /// </summary>
    [Fact]
    public async Task Una_conexion_de_integracion_que_no_se_puede_leer_no_es_visible()
    {
        using var escenario = await Escenario.CrearAsync(Roles.GestorCae, Roles.GestorCae);
        await escenario.AplicarMiddlewareAsync();
        var tenantActual = new TenantActualAmbiental { TenantId = escenario.TenantVisitado };
        var general = new ConexionIntegracion("cae@buzon-simulado.local", "General");
        var personalPropio = new ConexionIntegracion("propio@buzon-simulado.local", "Propio", gestorPropietarioId: escenario.Usuario);
        var personalAjeno = new ConexionIntegracion("ajeno@buzon-simulado.local", "Ajeno", gestorPropietarioId: Guid.NewGuid());
        await using var db = new ContextoDeCarteras(escenario, tenantActual, [], [], [],
            [general, personalPropio, personalAjeno]);
        var alcance = new AlcanceDatosService(db, escenario.Servicio, tenantActual, new SesionPrivilegiadaAusente());

        (await alcance.ConexionIntegracionVisibleAsync(Guid.NewGuid())).Should().BeFalse(
            "una conexión sin fila legible en el Tenant actual falla en cerrado");
        (await alcance.ConexionIntegracionVisibleAsync(general.Id)).Should().BeTrue();
        (await alcance.ConexionIntegracionVisibleAsync(personalPropio.Id)).Should().BeTrue();
        (await alcance.ConexionIntegracionVisibleAsync(personalAjeno.Id)).Should().BeFalse();
    }

    /// <summary>
    /// Una DelegacionTenant de Operador CAE externo del par (operador, propietario), fijada como origen de las
    /// operaciones externas de ese par que aún no lo tienen.
    /// </summary>
    private static DelegacionTenant AmpararDelPar(Guid operadorTenantId, Guid propietarioTenantId,
        IEnumerable<AsignacionOperacion> operaciones)
    {
        var delegacion = new DelegacionTenant(operadorTenantId, propietarioTenantId);
        foreach (var operacion in operaciones.Where(o => o.OrigenId is null
            && o.OperadorTenantId == operadorTenantId && o.PropietarioTenantId == propietarioTenantId))
            operacion.FijarOrigen(delegacion);
        return delegacion;
    }

    private sealed class ContextoDeCarteras : CaeManagerDbContext
    {
        private readonly AsignacionOperacion[] operaciones;
        private readonly AsignacionCartera[] carteras;
        private readonly ConexionIntegracion[] conexiones;
        private readonly DelegacionTenant[] delegaciones;

        /// <param name="delegaciones">Por omisión, una DelegacionTenant de Operador CAE externo activa y sin
        /// caducidad del Tenant de origen sobre el visitado, fijada como origen de las operaciones externas de ese
        /// par que aún no lo tengan (lo que hace el writer al abrirlas): los lectores de alcance exigen la
        /// delegación concreta de la que nació cada operación (AmparoDeOrigen). Quien pasa sus propias
        /// delegaciones fija el origen él mismo.</param>
        public ContextoDeCarteras(Escenario escenario, TenantActualAmbiental tenantActual, AsignacionOperacion[] operaciones,
            AsignacionCartera[] carteras, ApplicationUser[] usuarios, ConexionIntegracion[]? conexiones = null,
            DelegacionTenant[]? delegaciones = null)
            : base(new DbContextOptionsBuilder<CaeManagerDbContext>().Options, escenario.Protector, tenantActual)
        {
            this.operaciones = operaciones;
            this.carteras = carteras;
            this.conexiones = conexiones ?? [];
            this.delegaciones = delegaciones ?? [AmpararDelPar(escenario.TenantOrigen, escenario.TenantVisitado, operaciones)];
            // Después del constructor de EF, que inicializa los DbSets de Identity.
            Users = new ConjuntoDePruebas<ApplicationUser>(usuarios);
        }

        public override DbSet<TEntity> Set<TEntity>()
        {
            if (typeof(TEntity) == typeof(AsignacionOperacion))
                return (DbSet<TEntity>)(object)new ConjuntoDePruebas<AsignacionOperacion>(operaciones);
            if (typeof(TEntity) == typeof(AsignacionCartera))
                return (DbSet<TEntity>)(object)new ConjuntoDePruebas<AsignacionCartera>(carteras);
            if (typeof(TEntity) == typeof(ConexionIntegracion))
                return (DbSet<TEntity>)(object)new ConjuntoDePruebas<ConexionIntegracion>(conexiones);
            if (typeof(TEntity) == typeof(DelegacionTenant))
                return (DbSet<TEntity>)(object)new ConjuntoDePruebas<DelegacionTenant>(delegaciones);
            throw new NotSupportedException($"La prueba no debe consultar {typeof(TEntity).Name}.");
        }
    }

    private sealed class ConjuntoDePruebas<T>(IEnumerable<T> datos) : DbSet<T>, IQueryable<T>, IAsyncEnumerable<T> where T : class
    {
        private readonly IQueryable<T> consulta = Consulta(datos);
        public override Microsoft.EntityFrameworkCore.Metadata.IEntityType EntityType => throw new NotSupportedException();
        Type IQueryable.ElementType => typeof(T);
        Expression IQueryable.Expression => consulta.Expression;
        IQueryProvider IQueryable.Provider => consulta.Provider;
        IEnumerator<T> IEnumerable<T>.GetEnumerator() => consulta.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => consulta.GetEnumerator();
        public override IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
            ((IAsyncEnumerable<T>)consulta).GetAsyncEnumerator(cancellationToken);
    }
}