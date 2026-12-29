using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Usuarios.Commands.EliminarUsuarioPendiente;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Operaciones;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.IntegrationTests.Operaciones;

/// <summary>
/// El filtro de procedencia (<c>AmparoDeOrigen.AmparadasPorSuOrigen</c>, que en la contracción de la PR #2237 falla
/// cerrado sin origen) en cada lector de alcance de Infrastructure, leído como <c>cae_app_runtime</c>. Todas las pruebas usan el mismo estado discriminante: la
/// DelegacionTenant de origen se revoca y se reactiva con el SQL de la ranura anterior (solo <c>Activa</c>, sin cerrar
/// operaciones), así que la delegación vuelve a estar activa y sin caducar y la operación sigue vigente, pero su
/// contador de revocaciones ya no es el que guardó al nacer. En ese estado el resto del predicado de cada lector (el
/// que tenía en main, incluida la comprobación de una delegación activa del par donde la hay) deja pasar la operación:
/// solo el filtro de origen la quita. Por eso cada prueba falla si se borra el filtro de su lector, y cada una lleva un
/// control de que lo demás no cambió (la operación sigue vigente); una operación sin origen no cuenta nunca.
/// </summary>
public partial class OrigenDeOperacionExternaBajoRuntimeTests
{
    /// <summary>
    /// <c>AlcanceDatosService.ObtenerCarteraAsync</c>, por <c>ObtenerClienteIdsVisiblesAsync</c> de la Gestora CAE del
    /// Operador CAE externo dentro del Tenant propietario. Sin el filtro, <c>delegacionVigente</c> es cierto (la
    /// delegación vuelve a estar activa) y las dos operaciones están vigentes: el alcance tendría los dos Clientes
    /// empresariales.
    /// </summary>
    [Fact]
    public async Task El_alcance_de_cartera_no_cuenta_la_operacion_cuyo_origen_se_revoco_y_reactivo()
    {
        var conOrigen = await SembrarAcotadaConCarteraAsync();
        (await ClientesVisiblesDeLaGestoraAsync()).Should().BeEquivalentTo([_cliente], "control: con su origen vigente cuenta");

        var (sinOrigen, clienteSinOrigen) = await RevocarSembrarSinOrigenYReactivarAsync();
        await AfirmarVigentesAsync(conOrigen, sinOrigen);

        clienteSinOrigen.Should().NotBe(_cliente);
        (await ClientesVisiblesDeLaGestoraAsync()).Should().BeEmpty(
            "la operación con origen se revocó después de nacer; la sin origen falla cerrada aunque la delegación del par esté activa");
    }

    /// <summary>
    /// <c>DirectorioUsuariosTenant.ObtenerCarterasVigentesAsync</c> (columna «Ámbito efectivo» de <c>/usuarios</c> en el
    /// Tenant propietario). Este lector no mira ninguna delegación: sin el filtro pintaría los dos Clientes empresariales.
    /// </summary>
    [Fact]
    public async Task Las_carteras_vigentes_del_directorio_no_pintan_la_operacion_cuyo_origen_se_revoco_y_reactivo()
    {
        var conOrigen = await SembrarAcotadaConCarteraAsync();
        (await CarterasVigentesEnElPropietarioAsync())[_gestoraOperador.Id].ClienteIds
            .Should().BeEquivalentTo([_cliente], "control: con su origen vigente se pinta");

        var (sinOrigen, _) = await RevocarSembrarSinOrigenYReactivarAsync();
        await AfirmarVigentesAsync(conOrigen, sinOrigen);

        var carteras = await CarterasVigentesEnElPropietarioAsync();
        (carteras.TryGetValue(_gestoraOperador.Id, out var cartera) ? cartera.ClienteIds : [])
            .Should().BeEmpty("ni la operación con origen revocado ni la sin origen (falla cerrada) se pintan");
    }

    /// <summary>
    /// <c>DirectorioUsuariosTenant.TieneVinculoOperativoAsync</c> es una guarda de integridad y no aplica el filtro de
    /// origen (ronda 1 de Codex en la PR #2253, media 4): la Asignación de Cartera vigente sigue existiendo aunque su
    /// operación haya perdido el amparo, y borrar la cuenta pendiente la dejaría apuntando a un Id sin cuenta. Se
    /// ejerce por <see cref="EliminarUsuarioPendienteCommandHandler"/> desde el Operador CAE externo, la casa de la
    /// Gestora CAE. Esa cartera es su único vínculo: con el filtro de amparo en la guarda, el borrado pasaría. El control
    /// borra otra cuenta pendiente sin cartera por el mismo camino.
    /// </summary>
    [Fact]
    public async Task La_cuenta_pendiente_con_cartera_bajo_una_operacion_cuyo_origen_se_revoco_y_reactivo_no_se_elimina()
    {
        var pendiente = await SembrarUsuarioAsync("gestora-pendiente", _operador, Roles.GestorCae, conContrasena: false);
        var sinCartera = await SembrarUsuarioAsync("gestora-sin-cartera", _operador, Roles.GestorCae, conContrasena: false);
        var administradorOperador = await SembrarUsuarioAsync("admin-operador", _operador, Roles.Administrador);
        var conOrigen = await SembrarAcotadaConCarteraAsync(usuario: pendiente.Id);

        await RevocarYReactivarPorLaRanuraAnteriorAsync();
        await AfirmarVigentesAsync(conOrigen);
        (await CarterasAutorizadasDelOperadorAsync()).Should().NotContain(conOrigen,
            "control: la operación ya no autoriza; lo que se mide es la guarda, no la autorización");

        var control = await EliminarCuentaPendienteAsync(administradorOperador, sinCartera.Id);
        control.EsExitoso.Should().BeTrue(control.EsFallido ? control.Error.Codigo : string.Empty);

        var resultado = await EliminarCuentaPendienteAsync(administradorOperador, pendiente.Id);
        resultado.EsFallido.Should().BeTrue("su Asignación de Cartera sigue vigente aunque la operación ya no autorice");
        resultado.Error.Codigo.Should().Be(EliminarUsuarioPendienteCommandHandler.CarteraVigente.Codigo);
    }

    /// <summary>
    /// <c>ContextoOperativoConversacionService.ResolverAsync</c>: para un Cliente empresarial sin operación acotada, la
    /// única candidata externa es la del Tenant entero que abrió el alta, que nace con su origen. Este lector no mira
    /// ninguna delegación: sin el filtro seguiría devolviéndola y el hilo lo operaría el Operador CAE externo.
    /// </summary>
    [Fact]
    public async Task El_contexto_operativo_del_hilo_no_resuelve_la_operacion_cuyo_origen_se_revoco_y_reactivo()
    {
        var delTenantEntero = await OperacionDelTenantEnteroAsync();
        (await ResolverContextoOperativoAsync()).Should().Be(new OperacionDeConversacion(_operador, delTenantEntero),
            "control: con su origen vigente, la operación del Tenant entero opera el hilo");

        await RevocarYReactivarPorLaRanuraAnteriorAsync();
        await AfirmarVigentesAsync(delTenantEntero);

        ((await ResolverContextoOperativoAsync())?.OperadorCaeTenantId).Should().NotBe(_operador,
            "sin amparo de su origen, el Operador CAE externo no opera el hilo");
    }

    /// <summary>
    /// <c>ContextoOperativoConversacionService.AvisarCriticaAsync</c> revalida la operación antes de avisar. El control
    /// lo demuestra por el error: con el origen vigente pasa la revalidación y se detiene después, porque el Operador CAE
    /// externo no tiene Coordinador CAE, Dirección CAE ni Administrador. Tras revocar y reactivar, se detiene antes, en la revalidación;
    /// sin el filtro llegaría otra vez a buscar destinatarios.
    /// </summary>
    [Fact]
    public async Task El_aviso_critico_no_sale_hacia_una_operacion_cuyo_origen_se_revoco_y_reactivo()
    {
        var operacion = new OperacionDeConversacion(_operador, await OperacionDelTenantEnteroAsync());
        (await AvisarCriticaAsync(operacion)).Should().Contain("destinatarios",
            "control: con su origen vigente, la operación pasa la revalidación");

        await RevocarYReactivarPorLaRanuraAnteriorAsync();
        await AfirmarVigentesAsync(operacion.AsignacionOperacionId);

        (await AvisarCriticaAsync(operacion)).Should().Contain("ya no está vigente");
    }

    /// <summary>
    /// Decisión del 2026-12-24, con el directorio real y la RLS: sin Coordinador CAE ni Dirección CAE, el aviso va al
    /// Administrador del Tenant del Operador CAE. Quien ejecuta es el Administrador del Tenant propietario, cuya propia
    /// cuenta sí ve la RLS: no lo recibe.
    /// </summary>
    [Fact]
    public async Task El_aviso_critico_sin_equipo_llega_al_Administrador_del_Operador_CAE_y_no_al_del_propietario()
    {
        var administradorOperador = await SembrarUsuarioAsync("admin-operador", _operador, Roles.Administrador);
        var conversacion = new Conversacion("Asunto", _cliente);
        conversacion.CambiarPrioridad(PrioridadConversacion.Critica);
        var eventoId = conversacion.AvisoCriticaPendienteId!.Value;
        await using (var sembrado = ContextoPropietarioDeLaBase(_propietario))
        {
            sembrado.Conversaciones.Add(conversacion);
            await sembrado.SaveChangesAsync();
        }

        var operacion = await ResolverContextoOperativoAsync();
        operacion!.OperadorCaeTenantId.Should().Be(_operador, "control: la lleva el Operador CAE externo");
        using (var ambito = _arnes.Servicios.CreateScope())
        {
            var servicios = ambito.ServiceProvider;
            var contexto = servicios.GetRequiredService<CaeManagerDbContext>();
            var tenant = servicios.GetRequiredService<ITenantActual>();
            var sesion = FijarSesion(_administradorPropietario, Roles.Administrador);
            using (AmbitoTenantExplicito.Establecer(_propietario))
                await new ContextoOperativoConversacionService(contexto, tenant, Directorio(servicios, contexto, tenant, sesion),
                        new NotificacionUsuarioRepository(contexto), contexto, new TransaccionDeComando(contexto))
                    .AvisarCriticaAsync(operacion, eventoId, CancellationToken.None);
        }

        await using var verificacion = ContextoPropietarioDeLaBase();
        var avisos = await verificacion.NotificacionesUsuario.IgnoreQueryFilters().Where(n => n.EventoOrigenId == eventoId).ToListAsync();
        var aviso = avisos.Should().ContainSingle().Which;
        aviso.UsuarioDestinatarioId.Should().Be(administradorOperador.Id);
        aviso.TenantId.Should().Be(_operador);
        (await verificacion.Conversaciones.IgnoreQueryFilters().SingleAsync(c => c.Id == conversacion.Id))
            .AvisoCriticaPendienteId.Should().BeNull();
    }

    // ── Medida de los lectores ───────────────────────────────────────────────

    private async Task<IReadOnlyList<Guid>?> ClientesVisiblesDeLaGestoraAsync()
    {
        using var ambito = _arnes.Servicios.CreateScope();
        var servicios = ambito.ServiceProvider;
        var contexto = servicios.GetRequiredService<CaeManagerDbContext>();
        var gestora = FijarSesion(_gestoraOperador, Roles.GestorCae);
        using (AmbitoTenantExplicito.Establecer(_propietario))
            return await new AlcanceDatosService(contexto, gestora, servicios.GetRequiredService<ITenantActual>(),
                new SesionPrivilegiadaAusente()).ObtenerClienteIdsVisiblesAsync();
    }

    private async Task<IReadOnlyDictionary<Guid, CarteraDeUsuario>> CarterasVigentesEnElPropietarioAsync()
    {
        using var ambito = _arnes.Servicios.CreateScope();
        var servicios = ambito.ServiceProvider;
        var contexto = servicios.GetRequiredService<CaeManagerDbContext>();
        var administrador = FijarSesion(_administradorPropietario, Roles.Administrador);
        using (AmbitoTenantExplicito.Establecer(_propietario))
            return await Directorio(servicios, contexto, servicios.GetRequiredService<ITenantActual>(), administrador)
                .ObtenerCarterasVigentesAsync();
    }

    /// <summary>Por el Command real, en el Operador CAE externo, como cada pulsación de «Eliminar».</summary>
    private async Task<Result> EliminarCuentaPendienteAsync(ApplicationUser administradorOperador, Guid usuarioId)
    {
        using var ambito = _arnes.Servicios.CreateScope();
        var servicios = ambito.ServiceProvider;
        var contexto = servicios.GetRequiredService<CaeManagerDbContext>();
        var administrador = FijarSesion(administradorOperador, Roles.Administrador);
        var tenant = servicios.GetRequiredService<ITenantActual>();
        var directorio = Directorio(servicios, contexto, tenant, administrador);
        using (AmbitoTenantExplicito.Establecer(_operador))
        {
            var cuentas = new GestionCuentasUsuarioIdentity(
                servicios.GetRequiredService<UserManager<ApplicationUser>>(), new PuertaAccesoDatos(), directorio, contexto);
            var cuenta = (await cuentas.ObtenerAsync(usuarioId))!;
            return await new EliminarUsuarioPendienteCommandHandler(
                    cuentas, administrador, tenant, new TransaccionDeComando(contexto),
                    new AdministradoresDelTenant(contexto, directorio), new BloqueoCarteraUsuario(contexto))
                .Handle(new EliminarUsuarioPendienteCommand(usuarioId, cuenta.Version), CancellationToken.None);
        }
    }

    private async Task<OperacionDeConversacion?> ResolverContextoOperativoAsync()
    {
        using var ambito = _arnes.Servicios.CreateScope();
        var administrador = FijarSesion(_administradorPropietario, Roles.Administrador);
        using (AmbitoTenantExplicito.Establecer(_propietario))
            return await ContextoOperativo(ambito.ServiceProvider, administrador)
                .ResolverAsync(_propietario, _cliente, null, CancellationToken.None);
    }

    /// <summary>El mensaje del <see cref="InvalidOperationException"/> con que se detiene el aviso.</summary>
    private async Task<string> AvisarCriticaAsync(OperacionDeConversacion operacion)
    {
        using var ambito = _arnes.Servicios.CreateScope();
        var administrador = FijarSesion(_administradorPropietario, Roles.Administrador);
        using (AmbitoTenantExplicito.Establecer(_propietario))
        {
            var aviso = async () => await ContextoOperativo(ambito.ServiceProvider, administrador)
                .AvisarCriticaAsync(operacion, Guid.NewGuid(), CancellationToken.None);
            return (await aviso.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        }
    }

    /// <summary>
    /// Ninguna de las dos ramas que se miden llega a escribir avisos: el repositorio de notificaciones, la unidad de
    /// trabajo y la transacción van a null para que, si alguna llegara, la prueba falle ruidosamente. El arnés no registra el
    /// directorio de usuarios: se construye como en los demás tests de esta clase, sobre el mismo contexto.
    /// </summary>
    private static ContextoOperativoConversacionService ContextoOperativo(IServiceProvider servicios, ICurrentUserService usuario)
    {
        var contexto = servicios.GetRequiredService<CaeManagerDbContext>();
        var tenant = servicios.GetRequiredService<ITenantActual>();
        return new(contexto, tenant, Directorio(servicios, contexto, tenant, usuario), null!, null!, null!);
    }

    // ── Estado discriminante ─────────────────────────────────────────────────

    /// <summary>
    /// Revoca y reactiva la DelegacionTenant de origen como la ranura anterior: solo <c>Activa</c>. El trigger cuenta la
    /// revocación, y las operaciones que nacieron antes quedan sin amparo aunque la delegación vuelva a estar activa.
    /// </summary>
    private async Task RevocarYReactivarPorLaRanuraAnteriorAsync()
    {
        await EjecutarComoPropietarioAsync($"""UPDATE "DelegacionesTenant" SET "Activa" = false WHERE "Id" = '{_delegacion}'""");
        await EjecutarComoPropietarioAsync($"""UPDATE "DelegacionesTenant" SET "Activa" = true WHERE "Id" = '{_delegacion}'""");
    }

    /// <summary>
    /// Como <see cref="RevocarYReactivarPorLaRanuraAnteriorAsync"/>, pero mientras la delegación está revocada siembra
    /// otra operación acotada, a otro Cliente empresarial y con la cartera de la misma Gestora CAE: sin delegación activa
    /// el trigger no deduce su origen, y queda como una operación anterior a la migración, que falla cerrada.
    /// </summary>
    private async Task<(Guid Operacion, Guid Cliente)> RevocarSembrarSinOrigenYReactivarAsync()
    {
        await EjecutarComoPropietarioAsync($"""UPDATE "DelegacionesTenant" SET "Activa" = false WHERE "Id" = '{_delegacion}'""");

        Guid cliente;
        await using (var sembrado = ContextoPropietarioDeLaBase(_propietario))
        {
            var empresa = Empresa.CrearComoCliente("Cliente sin origen S.A.", "A58818501", false, null, null);
            sembrado.Empresas.Add(empresa);
            await sembrado.SaveChangesAsync();
            cliente = empresa.Id;
        }

        var sinOrigen = await SembrarAcotadaConCarteraAsync(cliente);
        await EjecutarComoPropietarioAsync($"""UPDATE "DelegacionesTenant" SET "Activa" = true WHERE "Id" = '{_delegacion}'""");

        await using var verificacion = ContextoPropietarioDeLaBase();
        (await verificacion.AsignacionesOperacion.SingleAsync(o => o.Id == sinOrigen)).OrigenId
            .Should().BeNull("control: nació con la delegación revocada, sin origen que deducir");
        return (sinOrigen, cliente);
    }

    /// <summary>
    /// Control de que la revocación de la ranura anterior no cerró nada: si hubiera cerrado la operación, el lector la
    /// excluiría por su estado y la prueba no mediría el filtro de origen.
    /// </summary>
    private async Task AfirmarVigentesAsync(params Guid[] operaciones)
    {
        await using var verificacion = ContextoPropietarioDeLaBase();
        (await verificacion.AsignacionesOperacion.Where(o => operaciones.Contains(o.Id)).Select(o => o.Estado).ToListAsync())
            .Should().HaveCount(operaciones.Length).And.OnlyContain(estado => estado == EstadoAsignacion.Vigente);
        (await verificacion.DelegacionesTenant.SingleAsync(d => d.Id == _delegacion))
            .Should().Match<Domain.Tenants.DelegacionTenant>(d => d.Activa && d.Revocaciones == 1,
                "la delegación de origen vuelve a estar activa, con una revocación desde que nacieron las operaciones");
    }
}
