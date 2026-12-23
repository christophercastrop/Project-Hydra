using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.CrearNotaInternaConversacion;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Operaciones;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Comunicaciones;

/// <summary>
/// El acceso a la conversación sigue vigente cuando se confirma lo que se escribe sobre ella (<see cref="EscrituraConVisibilidad"/>),
/// medido con «Anotar». La escritura y la retirada del acceso van por dos conexiones de <c>cae_app_runtime</c>, con los interceptores
/// de sesión RLS, sellado y concurrencia, los reintentos de producción y el alcance real. La cuenta propietaria de la base solo
/// siembra y comprueba. Que una transacción espere a la otra se comprueba en <c>pg_blocking_pids</c>, no con una pausa.
/// </summary>
public class EscrituraConVisibilidadBajoRlsTests : IAsyncLifetime
{
    private const string NoEncontrada = "Conversacion.NoEncontrada";
    private const string PorCartera = "Asignación de Cartera";
    private const string PorOperacion = "Asignación de Operación";
    private const string PorAcuerdoEntreTenants = "Delegación entre Tenants";
    private const string PorRevocacionEntera = "Delegación entre Tenants, con su operación y sus carteras";
    private const string PorCarteraDelEquipo = "Asignación de Cartera de su equipo";

    /// <summary>Muy por encima del tope de espera del bloqueo, para que lo que se cuelgue falle aquí.</summary>
    private static readonly TimeSpan Tope = TimeSpan.FromSeconds(30);

    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly Guid _gestorDelEquipo = Guid.NewGuid();
    private readonly Guid _quienRetira = Guid.NewGuid();
    private Guid _operador;
    private Guid _propietario;
    private Guid _clienteEmpresarial;
    private Guid _hilo;
    private Guid _hiloSinAncla;
    private Guid _operacion;

    public static TheoryData<string> Accesos =>
        new([PorCartera, PorOperacion, PorAcuerdoEntreTenants, PorRevocacionEntera, PorCarteraDelEquipo]);

    public async Task InitializeAsync()
    {
        await using var contexto = CrearPropietario();
        await contexto.Database.MigrateAsync();

        var operador = new Tenant("Operador CAE externo de prueba");
        var propietario = new Tenant("Tenant propietario de la conversación");
        contexto.Tenants.AddRange(operador, propietario);
        await contexto.SaveChangesAsync();
        (_operador, _propietario) = (operador.Id, propietario.Id);

        await using var delTenant = CrearPropietario();
        var cliente = Empresa.CrearComoCliente("Cliente empresarial de prueba", "B10380186", false, null, null);
        delTenant.Empresas.Add(cliente);
        await delTenant.SaveChangesAsync();
        _clienteEmpresarial = cliente.Id;

        var hilo = new Conversacion("Documentación pendiente", _clienteEmpresarial);
        var sinAncla = new Conversacion("Sin clasificar");
        delTenant.Conversaciones.AddRange(hilo, sinAncla);
        await delTenant.SaveChangesAsync();
        (_hilo, _hiloSinAncla) = (hilo.Id, sinAncla.Id);
    }

    public async Task DisposeAsync() => await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    // --- La retirada y la escritura a la vez -------------------------------

    [Theory]
    [MemberData(nameof(Accesos))]
    public async Task Si_la_retirada_va_primero_no_se_encuentra_y_no_se_escribe_nada(string acceso)
    {
        var usuario = await SembrarAccesoAsync(acceso);
        await using var retirada = CrearRuntimeDeRetirada(acceso);
        await using var runtime = CrearRuntime(usuario);
        var alcance = Alcance(runtime, usuario);
        (await alcance.ConversacionVisibleAsync(_clienteEmpresarial, null, null)).Should().BeTrue("control: antes de la retirada la alcanza, y queda memoizado");

        var pausa = new PausaAntesDeTerminar();
        var retirar = RetirarAsync(retirada, acceso, pausa);
        await pausa.EsperarAplicadaAsync(retirar);
        var anotar = AnotarAsync(runtime, usuario, _hilo, alcance);
        await EsperarBloqueadoPorAsync(retirada, anotar);
        pausa.Confirmar.SetResult(true);
        await retirar.WaitAsync(Tope);

        (await anotar.WaitAsync(Tope)).Error.Codigo.Should().Be(NoEncontrada);
        (await NotasAsync()).Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(Accesos))]
    public async Task Si_la_escritura_va_primero_la_retirada_espera_a_que_se_confirme_y_despues_se_aplica(string acceso)
    {
        var usuario = await SembrarAccesoAsync(acceso);
        await using var retirada = CrearRuntimeDeRetirada(acceso);
        await using var runtime = CrearRuntime(usuario);
        var guardado = new GuardadoQueEspera(runtime);

        var anotar = AnotarAsync(runtime, usuario, _hilo, guardado: guardado);
        await await Task.WhenAny(guardado.Escrita.Task, anotar).WaitAsync(Tope);
        guardado.Escrita.Task.IsCompletedSuccessfully.Should().BeTrue("control: la nota está escrita y sin confirmar");
        var retirar = RetirarAsync(retirada, acceso);
        await EsperarBloqueadoPorAsync(runtime, retirar);
        (await NotasAsync()).Should().Be(0, "control: la escritura aún no se ha confirmado");
        guardado.Confirmar.SetResult();

        (await anotar.WaitAsync(Tope)).EsExitoso.Should().BeTrue();
        await retirar.WaitAsync(Tope);
        (await NotasAsync()).Should().Be(1);

        (await AnotarAsync(runtime, usuario, _hilo)).Error.Codigo.Should().Be(NoEncontrada, "la retirada se aplicó");
        (await NotasAsync()).Should().Be(1);
    }

    /// <summary>Se responde pasado el tope, una sola vez y sin escribir nada, y el mismo circuito puede volver a intentarlo.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_la_retirada_no_termina_se_responde_que_se_reintente(bool conElCandadoDeCartera)
    {
        var usuario = await SembrarAccesoAsync(PorCartera);
        await using var retirada = CrearRuntimeDeRetirada(PorCartera);
        await using var runtime = CrearRuntime(usuario);
        var pausa = new PausaAntesDeTerminar();
        var retirar = conElCandadoDeCartera
            ? EnTransaccionAsync(retirada, () => new BloqueoCarteraUsuario(retirada).BloquearExclusivoAsync(_usuario), pausa)
            : RetirarAsync(retirada, PorCartera, pausa);
        await pausa.EsperarAplicadaAsync(retirar);
        var bloqueo = new BloqueoObservado(Bloqueo(runtime, usuario));

        var resultado = await AnotarAsync(runtime, usuario, _hilo, bloqueo: bloqueo).WaitAsync(Tope);

        resultado.Error.Should().Be(BloqueoAccesoEfectivoErrores.EsperaAgotada);
        bloqueo.Llamadas.Should().Be(1, "la espera agotada no se repite");
        (await NotasAsync()).Should().Be(0);
        pausa.Confirmar.SetResult(false);
        await retirar.WaitAsync(Tope);

        (await AnotarAsync(runtime, usuario, _hilo)).EsExitoso.Should().BeTrue("la retirada se deshizo: conserva el acceso");
        (await NotasAsync()).Should().Be(1);
    }

    /// <summary>Dos escrituras de la misma cuenta retienen lo mismo sin esperarse.</summary>
    [Fact]
    public async Task Dos_escrituras_a_la_vez_no_se_esperan()
    {
        var usuario = await SembrarAccesoAsync(PorCartera);
        await using var primera = CrearRuntime(usuario);
        await using var segunda = CrearRuntime(usuario);
        var guardado = new GuardadoQueEspera(primera);
        var anotar = AnotarAsync(primera, usuario, _hiloSinAncla, guardado: guardado);
        await await Task.WhenAny(guardado.Escrita.Task, anotar).WaitAsync(Tope);

        (await AnotarAsync(segunda, usuario, _hilo).WaitAsync(Tope)).EsExitoso.Should().BeTrue("la primera sigue sin confirmar");
        anotar.IsCompleted.Should().BeFalse("control del instrumento");
        guardado.Confirmar.SetResult();

        (await anotar.WaitAsync(Tope)).EsExitoso.Should().BeTrue();
        (await NotasAsync()).Should().Be(2);
    }

    // --- Transacción exterior y reintentos ---------------------------------

    [Fact]
    public async Task Dentro_de_una_transaccion_ya_abierta_se_retiene_hasta_que_termina_la_exterior()
    {
        var usuario = await SembrarAccesoAsync(PorCartera);
        await using var retirada = CrearRuntimeDeRetirada(PorCartera);
        await using var runtime = CrearRuntime(usuario);
        Task? retirar = null;

        await new TransaccionDeComando(runtime).EjecutarAsync(async _ =>
        {
            (await AnotarAsync(runtime, usuario, _hilo)).EsExitoso.Should().BeTrue();
            retirar = RetirarAsync(retirada, PorCartera);
            await EsperarBloqueadoPorAsync(runtime, retirar);
            return Result.Fallo(Error.Crear("Prueba.Deshacer", "La exterior se deshace."));
        }).WaitAsync(Tope);

        await retirar!.WaitAsync(Tope);
        (await NotasAsync()).Should().Be(0, "la nota va en la transacción exterior");
    }

    [Fact]
    public async Task Un_fallo_transitorio_repite_el_intento_entero_y_escribe_una_sola_vez()
    {
        var usuario = await SembrarAccesoAsync(PorCartera);
        await using var runtime = CrearRuntime(usuario);
        var guardado = new GuardadoQueFallaLaPrimeraVez(runtime);

        (await AnotarAsync(runtime, usuario, _hilo, guardado: guardado)).EsExitoso.Should().BeTrue();

        guardado.Intentos.Should().Be(2, "control del instrumento");
        (await NotasAsync()).Should().Be(1);
    }

    /// <summary>
    /// PostgreSQL confirma y la respuesta no llega: el reintento reconoce lo confirmado en vez de escribir otra nota, también si el
    /// acceso se retira entre los dos.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_se_pierde_la_respuesta_del_COMMIT_la_nota_y_su_auditoria_no_se_repiten(bool seRetiraDespues)
    {
        var usuario = await SembrarAccesoAsync(PorCartera);
        var perdida = new PerdidaDeRespuestaDelCommit(seRetiraDespues ? RetirarCarteraAsync : null);
        await using var runtime = CrearRuntime(
            usuario, new AuditoriaInterceptor(new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuario))), perdida);
        var bloqueo = new BloqueoObservado(Bloqueo(runtime, usuario));

        var resultado = await AnotarAsync(runtime, usuario, _hilo, bloqueo: bloqueo).WaitAsync(Tope);

        perdida.Provocada.Should().BeTrue("control del instrumento");
        perdida.IntercaladaTerminada.Should().Be(seRetiraDespues, "control: la retirada terminó antes de perder la respuesta");
        perdida.IntentosDeConfirmacion.Should().Be(1);
        bloqueo.Llamadas.Should().Be(1, "la escritura no se repite");
        resultado.EsExitoso.Should().BeTrue("la nota quedó confirmada en PostgreSQL");
        await using var comprobacion = CrearPropietario();
        (await comprobacion.Set<NotaInternaConversacion>().Select(n => n.Id).ToListAsync()).Should().Equal(resultado.Valor);
        (await comprobacion.Set<RegistroAuditoria>().Where(r => r.EntidadTipo == nameof(NotaInternaConversacion))
            .Select(r => r.EntidadId).ToListAsync()).Should().Equal(resultado.Valor);

        async Task RetirarCarteraAsync()
        {
            await using var retirada = CrearRuntimeDeRetirada(PorCartera);
            await RetirarAsync(retirada, PorCartera);
        }
    }

    [Fact]
    public async Task Sin_transaccion_no_se_puede_retener_el_acceso()
    {
        var usuario = await SembrarAccesoAsync(PorCartera);
        await using var runtime = CrearRuntime(usuario);

        var bloquear = () => Bloqueo(runtime, usuario).BloquearAsync();

        await bloquear.Should().ThrowAsync<InvalidOperationException>("el bloqueo se soltaría al terminar la sentencia");
    }

    [Fact]
    public async Task El_tope_de_espera_solo_rige_para_el_bloqueo()
    {
        var usuario = await SembrarAccesoAsync(PorCartera);
        await using var runtime = CrearRuntime(usuario);

        (await new TransaccionDeComando(runtime).EjecutarAsync(async _ =>
        {
            var antes = await TopeDeEsperaAsync(runtime);
            (await Bloqueo(runtime, usuario).BloquearAsync()).EsExitoso.Should().BeTrue();
            (await TopeDeEsperaAsync(runtime)).Should().Be(antes);
            return Result.Exito();
        })).EsExitoso.Should().BeTrue();
    }

    /// <summary>
    /// Un Gestor CAE con cartera se incorpora al equipo, por otra conexión y ya confirmado, justo después de retener el acceso: no
    /// está retenido, así que no cuenta en ese intento y se pide repetirlo. La misma instancia del circuito no conserva el alcance
    /// acotado de ese intento.
    /// </summary>
    [Fact]
    public async Task Quien_se_incorpora_al_equipo_mientras_se_escribe_no_cuenta_hasta_el_siguiente_intento()
    {
        var usuario = await SembrarEquipoAsync(yaIncorporado: false);
        await using var runtime = CrearRuntime(usuario);
        var alcance = Alcance(runtime, usuario);
        (await alcance.ConversacionVisibleAsync(_clienteEmpresarial, null, null)).Should().BeFalse("control: aún no lleva a nadie, y queda memoizado");
        var bloqueo = new BloqueoObservado(Bloqueo(runtime, usuario), trasElPrimero: IncorporarAlEquipoAsync);

        var resultado = await AnotarAsync(runtime, usuario, _hilo, alcance, bloqueo: bloqueo).WaitAsync(Tope);

        resultado.Error.Should().Be(BloqueoAccesoEfectivoErrores.CambioDeEquipo);
        bloqueo.Llamadas.Should().Be(1);
        (await NotasAsync()).Should().Be(0);

        (await alcance.ConversacionVisibleAsync(_clienteEmpresarial, null, null)).Should().BeTrue("la misma instancia vuelve a resolverlo");
        (await AnotarAsync(runtime, usuario, _hilo, alcance)).EsExitoso.Should().BeTrue();
        (await NotasAsync()).Should().Be(1);
    }

    private async Task IncorporarAlEquipoAsync()
    {
        await using var contexto = CrearRuntime(new CurrentUserServiceFalso(_quienRetira, Roles.Administrador, _propietario));
        await EnTransaccionAsync(contexto, async () =>
        {
            (await contexto.Users.SingleAsync(u => u.Id == _gestorDelEquipo)).CoordinadorUsuarioId = _usuario;
            (await contexto.SaveChangesAsync()).Should().BeGreaterThan(0, "control: la incorporación se escribe");
        });
    }

    // --- Los accesos que no salen de una Asignación de Cartera --------------

    [Fact]
    public async Task La_Direccion_CAE_del_Tenant_propietario_anota_sin_ninguna_asignacion()
    {
        var usuario = new CurrentUserServiceFalso(_usuario, Roles.DireccionCae, tenantOrigenId: _propietario);

        await DebeAnotarAsync(usuario, _hilo);
        await DebeAnotarAsync(usuario, _hiloSinAncla);
    }

    /// <summary>Alcanza el Tenant entero por la Asignación de Operación, y con él el triaje.</summary>
    [Fact]
    public async Task El_Coordinador_CAE_anota_por_operacion_y_en_el_triaje_sin_Asignacion_de_Cartera()
    {
        await SembrarOperacionExternaAsync(AmbitoAsignacion.Universal, conCartera: false);
        var coordinador = new CurrentUserServiceFalso(_usuario, Roles.CoordinadorCae, _operador, porOperacion: true);
        var gestor = new CurrentUserServiceFalso(_usuario, Roles.GestorCae, _operador, porOperacion: true);

        await DebeAnotarAsync(coordinador, _hilo);
        await DebeAnotarAsync(coordinador, _hiloSinAncla);
        await NoDebeEncontrarAsync(gestor, _hilo);
        await NoDebeEncontrarAsync(gestor, _hiloSinAncla);
    }

    [Fact]
    public async Task El_buzon_personal_propio_da_acceso_a_su_hilo_sin_ancla_y_el_ajeno_no()
    {
        await SembrarOperacionExternaAsync(AmbitoAsignacion.DeRelacionCliente(_clienteEmpresarial), conCartera: true);
        var usuario = new CurrentUserServiceFalso(_usuario, Roles.GestorCae, _operador, porOperacion: true);
        var propio = await SembrarHiloDeBuzonAsync("propio@ejemplo.test", _usuario);
        var ajeno = await SembrarHiloDeBuzonAsync("ajeno@ejemplo.test", Guid.NewGuid());

        await DebeAnotarAsync(usuario, propio);
        await NoDebeEncontrarAsync(usuario, ajeno);
        await NoDebeEncontrarAsync(usuario, _hiloSinAncla);
    }

    /// <summary>El Tenant pasa a ser solo Inbound después de autorizar la petición: la escritura lo vuelve a preguntar.</summary>
    [Fact]
    public async Task En_un_Tenant_solo_Inbound_solo_se_anota_en_los_hilos_con_Empresa()
    {
        var usuario = new CurrentUserServiceFalso(_usuario, Roles.DireccionCae, tenantOrigenId: _propietario);
        Guid conEmpresa;
        await using (var siembra = CrearPropietario())
        {
            var hilo = new Conversacion("De una Empresa", empresaId: _clienteEmpresarial);
            siembra.Conversaciones.Add(hilo);
            await siembra.SaveChangesAsync();
            conEmpresa = hilo.Id;
        }

        await DebeAnotarAsync(usuario, conEmpresa, criterio: new SoloInbound());
        await NoDebeEncontrarAsync(usuario, _hilo, criterio: new SoloInbound());
        await NoDebeEncontrarAsync(usuario, _hiloSinAncla, criterio: new SoloInbound());
    }

    [Fact]
    public async Task La_Sesion_Privilegiada_conserva_su_acceso_y_solo_en_el_Tenant_que_abrio()
    {
        var usuario = new CurrentUserServiceFalso(_usuario, rol: null, tenantOrigenId: _operador);

        await DebeAnotarAsync(usuario, _hilo, SesionEn(_propietario));
        await NoDebeEncontrarAsync(usuario, _hilo, SesionEn(_operador));
        await NoDebeEncontrarAsync(usuario, _hilo);
    }

    private static ISesionPrivilegiadaActual SesionEn(Guid tenant) => new SesionAbierta(
        new SesionPrivilegiadaActiva(Guid.NewGuid(), Guid.NewGuid(), tenant, CapacidadPrivilegio.BreakGlass, null));

    // --- Siembra -----------------------------------------------------------

    private async Task<CurrentUserServiceFalso> SembrarAccesoAsync(string acceso)
    {
        if (acceso != PorCarteraDelEquipo)
        {
            await SembrarOperacionExternaAsync(AmbitoAsignacion.Universal, conCartera: true);
            return new CurrentUserServiceFalso(_usuario, Roles.GestorCae, _operador, porOperacion: true);
        }

        return await SembrarEquipoAsync(yaIncorporado: true);
    }

    /// <summary>En su propio Tenant, el Coordinador CAE alcanza lo que lleva su equipo: la cartera es del Gestor CAE.</summary>
    private async Task<CurrentUserServiceFalso> SembrarEquipoAsync(bool yaIncorporado)
    {
        await using var contexto = CrearPropietario();
        var correo = $"u-{_gestorDelEquipo:N}@ejemplo.test";
        contexto.Users.Add(new ApplicationUser
        {
            Id = _gestorDelEquipo,
            UserName = correo,
            NormalizedUserName = correo.ToUpperInvariant(),
            Email = correo,
            NormalizedEmail = correo.ToUpperInvariant(),
            SecurityStamp = Guid.NewGuid().ToString(),
            NombreCompleto = "Gestor CAE del equipo",
            CoordinadorUsuarioId = yaIncorporado ? _usuario : null,
            TenantId = _propietario
        });
        var ahora = DateTime.UtcNow;
        var raiz = AsignacionOperacion.Raiz(_propietario, ServicioCae.Outbound, ahora.AddDays(-2), ahora);
        contexto.AsignacionesOperacion.Add(raiz);
        contexto.AsignacionesCartera.Add(AsignacionCartera.Interna(
            raiz, _gestorDelEquipo, AmbitoAsignacion.Universal, ahora.AddDays(-1), null, ahora));
        await contexto.SaveChangesAsync();
        _operacion = raiz.Id;
        return new CurrentUserServiceFalso(_usuario, Roles.CoordinadorCae, _propietario);
    }

    private async Task SembrarOperacionExternaAsync(AmbitoAsignacion ambito, bool conCartera)
    {
        await using var contexto = CrearPropietario();
        var ahora = DateTime.UtcNow;
        var operacion = AsignacionOperacion.Externa(_propietario, _operador, ServicioCae.Outbound, ambito, ahora, null, ahora);
        OperacionExternaAmparada.Agregar(contexto, operacion);
        if (conCartera)
            contexto.AsignacionesCartera.Add(AsignacionCartera.Externa(
                operacion, _usuario, Roles.GestorCae, AmbitoAsignacion.Universal, ahora, null, ahora));
        await contexto.SaveChangesAsync();
        _operacion = operacion.Id;
    }

    private async Task<Guid> SembrarHiloDeBuzonAsync(string direccion, Guid propietarioDelBuzon)
    {
        await using var contexto = CrearPropietario();
        var buzon = new ConexionIntegracion(direccion, "Buzón personal", gestorPropietarioId: propietarioDelBuzon);
        contexto.ConexionesIntegracion.Add(buzon);
        await contexto.SaveChangesAsync();
        var hilo = new Conversacion("Recibido en un buzón personal");
        hilo.AsociarConexion(buzon.Id, $"hilo-{direccion}");
        contexto.Conversaciones.Add(hilo);
        await contexto.SaveChangesAsync();
        return hilo.Id;
    }

    /// <summary>
    /// Retira el acceso con la identidad de producción: <c>cae_app_runtime</c>, con el Tenant propietario activo. La cartera del
    /// Gestor CAE externo la cierra el catálogo, y la revocación entera hace lo que <c>DesactivarDelegacionTenantCommand</c>. La
    /// operación y la delegación se cierran además solas, sin sus carteras, para que la espera sea por esa fila y no por otra. La
    /// cartera interna del equipo se cierra como el servicio de caducidad, que va sin usuario.
    /// </summary>
    private Task RetirarAsync(CaeManagerDbContext contexto, string acceso, PausaAntesDeTerminar? pausa = null) =>
        EnTransaccionAsync(contexto, async () =>
        {
            switch (acceso)
            {
                case PorCartera:
                    (await new CatalogoIncorporacionCartera(contexto, QuienRetira())
                        .RetirarCarteraUniversalAsync(_propietario, _operador, _usuario, _quienRetira)).Should().BeTrue("control: hay cartera que retirar");
                    break;
                case PorOperacion:
                    (await contexto.AsignacionesOperacion.SingleAsync(o => o.Id == _operacion)).Cerrar(MotivoCierreAsignacion.Revocada, DateTime.UtcNow);
                    break;
                case PorAcuerdoEntreTenants:
                    await DesactivarDelegacionAsync(contexto);
                    break;
                case PorRevocacionEntera:
                    await DesactivarDelegacionAsync(contexto);
                    await new AsignacionesOperativasWriter(contexto, new TenantActualAmbiental { TenantId = _propietario }, QuienRetira())
                        .CerrarOperacionDelegadaAsync(_propietario, _operador, MotivoCierreAsignacion.Revocada);
                    break;
                case PorCarteraDelEquipo:
                    (await contexto.AsignacionesCartera.SingleAsync(c => c.AsignacionOperacionId == _operacion))
                        .Cerrar(MotivoCierreAsignacion.Expirada, DateTime.UtcNow);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(acceso), acceso, null);
            }

            (await contexto.SaveChangesAsync()).Should().BeGreaterThan(0, "control: la retirada escribe la fila");
        }, pausa);

    private async Task DesactivarDelegacionAsync(CaeManagerDbContext contexto)
    {
        var delegaciones = new DelegacionTenantRepository(contexto);
        var id = await contexto.DelegacionesTenant.Where(d => d.TenantClienteId == _propietario).Select(d => d.Id).SingleAsync();
        (await delegaciones.BloquearYReleerAsync(id)).Should().BeTrue("control: la delegación existe");
        (await delegaciones.ObtenerPorIdAsync(id))!.Desactivar();
    }

    private static async Task EnTransaccionAsync(CaeManagerDbContext contexto, Func<Task> cambio, PausaAntesDeTerminar? pausa = null)
    {
        var confirma = true;
        var resultado = await new TransaccionDeComando(contexto).EjecutarAsync(async _ =>
        {
            await cambio();
            if (pausa is not null)
                confirma = await pausa.AvisarYEsperarAsync();
            return confirma ? Result.Exito() : Result.Fallo(Error.Crear("Prueba.Deshacer", "El cambio se deshace."));
        });
        resultado.EsExitoso.Should().Be(confirma);
    }

    // --- Instrumentos ------------------------------------------------------

    private async Task DebeAnotarAsync(
        ICurrentUserService usuario, Guid hilo, ISesionPrivilegiadaActual? sesion = null, ICriterioDeOutbound? criterio = null)
    {
        var antes = await NotasAsync();
        await using var runtime = CrearRuntime(usuario);
        (await AnotarAsync(runtime, usuario, hilo, sesion: sesion, criterio: criterio)).EsExitoso.Should().BeTrue();
        (await NotasAsync()).Should().Be(antes + 1);
    }

    private async Task NoDebeEncontrarAsync(
        ICurrentUserService usuario, Guid hilo, ISesionPrivilegiadaActual? sesion = null, ICriterioDeOutbound? criterio = null)
    {
        var antes = await NotasAsync();
        await using var runtime = CrearRuntime(usuario);
        (await AnotarAsync(runtime, usuario, hilo, sesion: sesion, criterio: criterio)).Error.Codigo.Should().Be(NoEncontrada);
        (await NotasAsync()).Should().Be(antes);
    }

    private Task<Result<Guid>> AnotarAsync(
        CaeManagerDbContext runtime, ICurrentUserService usuario, Guid hilo, AlcanceDatosService? alcance = null,
        IUnitOfWork? guardado = null, ISesionPrivilegiadaActual? sesion = null, ICriterioDeOutbound? criterio = null,
        IBloqueoAccesoEfectivo? bloqueo = null)
    {
        alcance ??= Alcance(runtime, usuario, sesion);
        var escritura = new EscrituraConVisibilidad(
            new TransaccionDeComando(runtime), bloqueo ?? Bloqueo(runtime, usuario, sesion),
            new MemoriasDeAutorizacion(alcance, [], usuario, criterio ?? new ConOutbound()), alcance,
            new ConversacionRepository(runtime), runtime);
        return new CrearNotaInternaConversacionCommandHandler(
                escritura, new NotaInternaConversacionRepository(runtime), usuario, guardado ?? runtime)
            .Handle(new CrearNotaInternaConversacionCommand(hilo, "Llamar antes de las diez."), CancellationToken.None);
    }

    private AlcanceDatosService Alcance(
        CaeManagerDbContext runtime, ICurrentUserService usuario, ISesionPrivilegiadaActual? sesion = null) =>
        new(runtime, usuario, new TenantActualAmbiental { TenantId = _propietario }, sesion ?? new SesionPrivilegiadaAusente());

    private BloqueoAccesoEfectivo Bloqueo(
        CaeManagerDbContext runtime, ICurrentUserService usuario, ISesionPrivilegiadaActual? sesion = null) =>
        new(runtime, new TenantActualAmbiental { TenantId = _propietario }, usuario, sesion ?? new SesionPrivilegiadaAusente(),
            new BloqueoCarteraUsuario(runtime));

    /// <summary>Hasta que alguna sesión espere a la de <paramref name="quienRetiene"/>. Si <paramref name="quienEspera"/> termina antes, no esperó.</summary>
    private async Task EsperarBloqueadoPorAsync(CaeManagerDbContext quienRetiene, Task quienEspera)
    {
        var retiene = ((NpgsqlConnection)quienRetiene.Database.GetDbConnection()).ProcessID;
        await using var observador = CrearPropietario();
        for (var limite = DateTime.UtcNow + Tope; DateTime.UtcNow < limite; await Task.Delay(25))
        {
            var esperan = await observador.Database.SqlQuery<int>(
                $"""SELECT count(*)::int AS "Value" FROM pg_stat_activity WHERE {retiene} = ANY(pg_blocking_pids(pid))""").SingleAsync();
            if (esperan > 0) return;
            if (quienEspera.IsCompleted)
            {
                await quienEspera;
                break;
            }
        }

        throw new Xunit.Sdk.XunitException("Nadie esperó a la transacción que retiene las filas.");
    }

    private static async Task<string> TopeDeEsperaAsync(CaeManagerDbContext contexto) =>
        await contexto.Database.SqlQuery<string>($"""SELECT current_setting('lock_timeout') AS "Value" """).SingleAsync();

    private async Task<int> NotasAsync()
    {
        await using var contexto = CrearPropietario();
        return await contexto.Set<NotaInternaConversacion>().IgnoreQueryFilters().CountAsync();
    }

    private CaeManagerDbContext CrearPropietario()
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _propietario == Guid.Empty ? null : _propietario };
        return new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>()
                .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
                .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
                .Options,
            new EphemeralDataProtectionProvider(), tenantActual);
    }

    private CurrentUserServiceFalso QuienRetira() => new(_quienRetira, Roles.CoordinadorCae, _operador, porOperacion: true);

    private CaeManagerDbContext CrearRuntimeDeRetirada(string acceso) =>
        CrearRuntime(acceso == PorCarteraDelEquipo ? new CurrentUserServiceFalso() : QuienRetira());

    private CaeManagerDbContext CrearRuntime(ICurrentUserService usuario, params IInterceptor[] adicionales)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _propietario };
        return new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>()
                .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion), npgsql => npgsql.EnableRetryOnFailure())
                .AddInterceptors(adicionales)
                .AddInterceptors(
                    new TenantRlsConnectionInterceptor(tenantActual, new SinClienteActivo(), usuario, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                    new TenantSelladoInterceptor(tenantActual),
                    new ConcurrenciaOptimistaInterceptor())
                .Options,
            new EphemeralDataProtectionProvider(), tenantActual);
    }

    /// <summary>Deja los cambios escritos y la transacción sin terminar hasta que se le diga si confirma.</summary>
    private sealed class PausaAntesDeTerminar
    {
        private readonly TaskCompletionSource _aplicada = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Confirmar { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> AvisarYEsperarAsync()
        {
            _aplicada.TrySetResult();
            return Confirmar.Task.WaitAsync(Tope);
        }

        public async Task EsperarAplicadaAsync(Task transaccion)
        {
            await await Task.WhenAny(_aplicada.Task, transaccion).WaitAsync(Tope);
            _aplicada.Task.IsCompletedSuccessfully.Should().BeTrue("control: los cambios están escritos y sin confirmar");
        }
    }

    /// <summary>El bloqueo real, contando las llamadas y con lo que otro confirma justo después de la primera.</summary>
    private sealed class BloqueoObservado(IBloqueoAccesoEfectivo bloqueo, Func<Task>? trasElPrimero = null) : IBloqueoAccesoEfectivo
    {
        public int Llamadas { get; private set; }

        public async Task<Result<EquipoBloqueado>> BloquearAsync(CancellationToken cancellationToken = default)
        {
            Llamadas++;
            var resultado = await bloqueo.BloquearAsync(cancellationToken);
            if (Llamadas == 1 && trasElPrimero is not null)
                await trasElPrimero();
            return resultado;
        }
    }

    /// <summary>Escribe la nota, avisa y no deja confirmar hasta que se le diga.</summary>
    private sealed class GuardadoQueEspera(IUnitOfWork contexto) : IUnitOfWork
    {
        public TaskCompletionSource Escrita { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Confirmar { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            var escritas = await contexto.SaveChangesAsync(cancellationToken);
            Escrita.TrySetResult();
            await Confirmar.Task.WaitAsync(Tope, cancellationToken);
            return escritas;
        }
    }

    private sealed class GuardadoQueFallaLaPrimeraVez(IUnitOfWork contexto) : IUnitOfWork
    {
        public int Intentos { get; private set; }

        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            var escritas = await contexto.SaveChangesAsync(cancellationToken);
            return ++Intentos == 1
                ? throw new PostgresException("interbloqueo simulado", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected)
                : escritas;
        }
    }

    private sealed class ConOutbound : ICriterioDeOutbound
    {
        public Task<bool> AdmiteOutboundAsync(PapelActivo papel, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<bool> CierraPorSoloInboundAsync(PapelActivo papel, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class SoloInbound : ICriterioDeOutbound
    {
        public Task<bool> AdmiteOutboundAsync(PapelActivo papel, CancellationToken cancellationToken = default) => Task.FromResult(false);

        public Task<bool> CierraPorSoloInboundAsync(PapelActivo papel, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class SesionAbierta(SesionPrivilegiadaActiva sesion) : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(sesion);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) => ObtenerAsync(cancellationToken);
    }

    private sealed class SinClienteActivo : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}