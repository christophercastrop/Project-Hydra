using System.Data.Common;
using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.AlertasCriticas;
using CaeManager.Application.Comunicaciones.Commands.AplicarMacro;
using CaeManager.Application.Comunicaciones.Commands.ConfirmarClasificacionRuidoMensaje;
using CaeManager.Application.Comunicaciones.Commands.DescartarSugerenciaGestion;
using CaeManager.Application.Comunicaciones.Commands.DescartarSugerenciaVisita;
using CaeManager.Application.Comunicaciones.Commands.GenerarRespuestaSugerida;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Application.Cumplimiento;
using CaeManager.Application.Gestiones.Commands.CrearGestionesParaTrabajador;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Telemetria.Commands.RegistrarTramoGestion;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Incidencias;
using CaeManager.Domain.Telemetria;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using Doble = CaeManager.Web.Tests.LecturasTrasUnCambioDeOtroCircuitoTests.Doble;

namespace CaeManager.Web.Tests;

/// <summary>
/// Los Commands de Comunicaciones deciden el acceso con las anclas que el hilo tiene en la base, aunque el circuito lo
/// tenga rastreado de antes de una reasignación; y el que tarda (Vega) lo decide otra vez antes de guardar.
/// </summary>
public class ComandosTrasReasignarElHiloEnOtroCircuitoTests : HiloReasignadoEnOtroCircuito
{
    private const string Telefono = "+34600000000";

    [Fact]
    public async Task No_se_aplica_una_macro_con_los_datos_del_hilo_reasignado_fuera_de_la_cartera()
    {
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        await ReasignarDesdeOtroCircuitoAsync(Guid.NewGuid());

        // Sin relleno ni eventos: si el alcance dejara pasar, fallaría al usarlos.
        var resultado = await new AplicarMacroCommandHandler(new ConversacionRepository(circuito), null!, Cartera, null!, circuito, circuito)
            .Handle(new(_conversacionId, Guid.NewGuid()), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.NoEncontrada");
    }

    /// <summary>La macro es exclusiva del Cliente empresarial del hilo: reasignado al guardar, ni el evento ni el texto salen.</summary>
    [Fact]
    public async Task Si_el_hilo_se_reasigna_en_el_propio_guardado_no_se_aplica_la_macro()
    {
        var macro = new MacroRespuesta("Exclusiva", "Texto para el Cliente empresarial anterior", _clienteEmpresarialEnCartera);
        await SembrarAsync(macro);
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        var relleno = new RellenoMacroRespuesta(circuito, circuito, circuito, circuito, circuito, null!, Cartera);
        var aplicar = () => new AplicarMacroCommandHandler(
                new ConversacionRepository(circuito), relleno, Cartera, new EventoConversacionRepository(circuito), circuito, circuito)
            .Handle(new(_conversacionId, macro.Id), CancellationToken.None);
        (await aplicar()).EsExitoso.Should().BeTrue("control: sin cambio ajeno se aplica");

        await DebeFrenarloLaVersionAsync(circuito, aplicar);

        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.EventosConversacion.CountAsync()).Should().Be(1, "solo queda el del control");
    }

    [Fact]
    public async Task Si_el_hilo_se_reasigna_en_el_propio_guardado_no_se_confirma_el_ruido()
    {
        await SembrarAsync(new ClasificacionRuidoMensaje(_mensajeEntranteId, esNotificacionAutomatica: true, proveedorPlataformaCaeId: null));
        await using var circuito = await CircuitoConElHiloAbiertoAsync();

        await DebeFrenarloLaVersionAsync(circuito, () => new ConfirmarClasificacionRuidoMensajeCommandHandler(
                new ClasificacionRuidoMensajeRepository(circuito), new ClasificacionRuidoDetalleGestionRepository(circuito), circuito,
                new ConversacionRepository(circuito), Cartera, circuito, circuito)
            .Handle(new(_mensajeEntranteId), CancellationToken.None));

        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.ClasificacionesRuidoMensaje.SingleAsync()).ConfirmadaManualmente.Should().BeFalse();
    }

    [Fact]
    public async Task Si_el_hilo_se_reasigna_en_el_propio_guardado_no_se_descarta_la_sugerencia_de_Gestion()
    {
        var sugerencia = new SugerenciaGestionCorreo(_mensajeEntranteId, "Resumen", 90);
        var detalle = sugerencia.AgregarDetalle(Guid.NewGuid(), Guid.NewGuid(), 90, 90);
        await SembrarAsync(sugerencia);
        await using var circuito = await CircuitoConElHiloAbiertoAsync();

        await DebeFrenarloLaVersionAsync(circuito, () => new DescartarSugerenciaGestionCorreoCommandHandler(
                new DetalleSugerenciaGestionCorreoRepository(circuito), circuito, new ConversacionRepository(circuito), Cartera,
                Doble.De<ICurrentUserService>(Guid.NewGuid()), circuito, circuito)
            .Handle(new(detalle.Id), CancellationToken.None));

        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.DetallesSugerenciaGestionCorreo.SingleAsync()).Resuelta.Should().BeFalse();
    }

    [Fact]
    public async Task Si_el_hilo_se_reasigna_en_el_propio_guardado_no_se_resuelve_la_alerta_critica()
    {
        var alerta = await AlertaDelHiloAsync();
        await SembrarAsync(alerta);
        await using var circuito = await CircuitoConElHiloAbiertoAsync();

        // Sin servicio de avisos: descartar no avisa a nadie.
        await DebeFrenarloLaVersionAsync(circuito, () => new ResolverAlertaCriticaCommandHandler(
                new AlertaCriticaRepository(circuito, Tenant), AccesoDeDireccion(circuito), null!, new IncidenciaRepository(circuito), Cartera,
                new ConversacionRepository(circuito), circuito, circuito)
            .Handle(new(_conversacionId, alerta.Id, ConfirmarYDerivar: false), CancellationToken.None));

        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.AlertasCriticasConversacion.SingleAsync()).Estado.Should().Be(EstadoAlertaCritica.Pendiente);
    }

    /// <summary>Confirmar y derivar avisa además a la Dirección CAE: con el guardado frenado tampoco queda el aviso.</summary>
    [Fact]
    public async Task Si_el_hilo_se_reasigna_en_el_propio_guardado_no_se_deriva_la_alerta_critica_ni_se_avisa()
    {
        var alerta = await AlertaDelHiloAsync();
        await SembrarAsync(alerta);
        var avisado = Guid.NewGuid();
        Task<Result> ConfirmarYDerivarAsync(CaeManagerDbContext circuito) => new ResolverAlertaCriticaCommandHandler(
                new AlertaCriticaRepository(circuito, Tenant), AccesoDeDireccion(circuito),
                new AlertaCriticaService(null!, new NotificacionUsuarioRepository(circuito),
                    Doble.De<IDirectorioUsuariosService>((IReadOnlyList<Guid>)new[] { avisado }),
                    new CaeManager.Infrastructure.Comunicaciones.CoordinadoresQueVenConversacion(circuito, Tenant, null!, null!), Tenant, null!, null!, null!,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<AlertaCriticaService>.Instance),
                new IncidenciaRepository(circuito), Cartera, new ConversacionRepository(circuito), circuito, circuito)
            .Handle(new(_conversacionId, alerta.Id, ConfirmarYDerivar: true), CancellationToken.None);

        await using (var circuito = await CircuitoConElHiloAbiertoAsync())
            await DebeFrenarloLaVersionAsync(circuito, () => ConfirmarYDerivarAsync(circuito));

        await using (var comprobacion = CrearContexto(_tenant))
        {
            (await comprobacion.AlertasCriticasConversacion.SingleAsync()).Estado.Should().Be(EstadoAlertaCritica.Pendiente);
            (await comprobacion.NotificacionesUsuario.AnyAsync()).Should().BeFalse();
        }

        await ReasignarDesdeOtroCircuitoAsync(_clienteEmpresarialEnCartera);
        await using (var circuito = await CircuitoConElHiloAbiertoAsync())
            (await ConfirmarYDerivarAsync(circuito)).EsExitoso.Should().BeTrue();
        await using var control = CrearContexto(_tenant);
        (await control.NotificacionesUsuario.Select(n => n.UsuarioDestinatarioId).ToListAsync())
            .Should().Equal([avisado], "control: sin cambio ajeno sí se avisa");
    }

    [Fact]
    public async Task Si_el_hilo_se_reasigna_en_el_propio_guardado_no_se_deshace_la_derivacion_de_la_alerta_critica()
    {
        var incidencia = new Incidencia(Guid.NewGuid(), null, TipoIncidencia.Incumplimiento, GravedadIncidencia.Grave,
            DateOnly.FromDateTime(DateTime.UtcNow), "Inspección de Trabajo");
        var alerta = await AlertaDelHiloAsync();
        alerta.Resolver(confirmarYDerivar: true, _tenant, DateTime.UtcNow, incidencia.Id);
        await SembrarAsync(incidencia);
        await SembrarAsync(alerta);
        var cartera = Doble.De<IAlcanceDatosService>((IReadOnlyList<Guid>)new[] { _clienteEmpresarialEnCartera, incidencia.CentroId });
        await using var circuito = await CircuitoConElHiloAbiertoAsync();

        await DebeFrenarloLaVersionAsync(circuito, () => new DeshacerDerivacionAlertaCriticaCommandHandler(
                new AlertaCriticaRepository(circuito, Tenant), AccesoDeDireccion(circuito), new IncidenciaRepository(circuito), cartera,
                new NotificacionUsuarioRepository(circuito), new ConversacionRepository(circuito), circuito, circuito)
            .Handle(new(_conversacionId, alerta.Id, incidencia.Id), CancellationToken.None));

        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.AlertasCriticasConversacion.SingleAsync()).Estado.Should().Be(EstadoAlertaCritica.ConfirmadaYDerivada);
        (await comprobacion.Incidencias.CountAsync()).Should().Be(1, "la Incidencia no se elimina");
    }

    private TenantActualAmbiental Tenant => new() { TenantId = _tenant };

    /// <summary>La alerta de un mensaje que el hilo tiene guardado; ella queda sin guardar.</summary>
    private async Task<AlertaCriticaConversacion> AlertaDelHiloAsync()
    {
        await using var siembra = CrearContexto(_tenant);
        var mensaje = (await new ConversacionRepository(siembra).ObtenerPorIdAsync(_conversacionId))!.AgregarMensaje(
            DireccionMensaje.Entrante, CanalConversacion.Correo, "contacto@ejemplo.es", "Inspección de Trabajo");
        await siembra.SaveChangesAsync();
        return new(mensaje, "Inspección de Trabajo", "inspección de trabajo", _tenant, DateTime.UtcNow);
    }

    /// <summary>La persona lleva el Id del Tenant: el doble responde lo mismo a los dos.</summary>
    private AccesoAlertaCritica AccesoDeDireccion(CaeManagerDbContext circuito) => new(
        Doble.De<ICurrentUserService>(_tenant, "DireccionCae"), Doble.De<ISesionPrivilegiadaActual>(), Tenant, circuito, Cartera,
        Doble.De<IDirectorioUsuariosService>());

    public enum CambioAlGuardarElTramo
    {
        OtroCorreo,
        ReasignadoEnLaCartera,
        ReasignadoFueraDeLaCartera
    }

    /// <summary>
    /// Un choque de versión no pierde el tramo: se repite una vez decidiendo de nuevo el acceso y el Cliente empresarial. Sin
    /// acceso no se registra, y nunca queda anotado al Cliente empresarial anterior.
    /// </summary>
    [Theory]
    [InlineData(CambioAlGuardarElTramo.OtroCorreo)]
    [InlineData(CambioAlGuardarElTramo.ReasignadoEnLaCartera)]
    [InlineData(CambioAlGuardarElTramo.ReasignadoFueraDeLaCartera)]
    public async Task Si_el_hilo_cambia_en_el_propio_guardado_el_tramo_se_repite_una_vez_con_lo_guardado(CambioAlGuardarElTramo cambio)
    {
        await SembrarAsync(ConMedicionActiva());
        var otroEnCartera = Guid.NewGuid();
        var cartera = Doble.De<IAlcanceDatosService>((IReadOnlyList<Guid>)new[] { _clienteEmpresarialEnCartera, otroEnCartera });
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        var guardados = 0;
        circuito.SavingChanges += (_, _) =>
        {
            if (++guardados == 1)
                (cambio switch
                {
                    CambioAlGuardarElTramo.OtroCorreo => RecibirDesdeOtroCircuitoAsync("contacto@ejemplo.es", esAutomatico: false),
                    CambioAlGuardarElTramo.ReasignadoEnLaCartera => ReasignarDesdeOtroCircuitoAsync(otroEnCartera),
                    _ => ReasignarDesdeOtroCircuitoAsync(Guid.NewGuid())
                }).GetAwaiter().GetResult();
        };

        var resultado = await RegistrarTramoAsync(circuito, segundos: 60, cartera);

        var seRegistra = cambio != CambioAlGuardarElTramo.ReasignadoFueraDeLaCartera;
        resultado.EsExitoso.Should().Be(seRegistra);
        if (!seRegistra)
            resultado.Error.Codigo.Should().Be("TiempoGestion.ConversacionNoEncontrada");
        guardados.Should().Be(seRegistra ? 2 : 1, "control: el primer guardado choca");
        (await circuito.SaveChangesAsync()).Should().Be(0, "no queda nada pendiente en el circuito");
        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.RegistrosTiempoGestion.Select(r => r.ClienteId).ToListAsync()).Should().Equal(cambio switch
        {
            CambioAlGuardarElTramo.OtroCorreo => new Guid?[] { _clienteEmpresarialEnCartera },
            CambioAlGuardarElTramo.ReasignadoEnLaCartera => [otroEnCartera],
            _ => []
        });
    }

    [Fact]
    public async Task Si_el_hilo_cambia_tambien_en_el_segundo_guardado_el_tramo_no_se_intenta_mas()
    {
        await SembrarAsync(ConMedicionActiva());
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        var guardados = 0;
        circuito.SavingChanges += (_, _) =>
        {
            guardados++;
            RecibirDesdeOtroCircuitoAsync("contacto@ejemplo.es", esAutomatico: false).GetAwaiter().GetResult();
        };

        await FluentActions.Awaiting(() => RegistrarTramoAsync(circuito, segundos: 60)).Should().ThrowAsync<DbUpdateConcurrencyException>();

        guardados.Should().Be(2);
        circuito.ChangeTracker.HasChanges().Should().BeFalse("no queda nada pendiente en el circuito");
        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.RegistrosTiempoGestion.AnyAsync()).Should().BeFalse();
    }

    /// <summary>
    /// El cambio cae entre leer las anclas del hilo y cargarlo: el choque llega como resultado, antes de guardar nada, y
    /// también se repite.
    /// </summary>
    [Fact]
    public async Task Si_el_hilo_se_reasigna_entre_las_dos_lecturas_de_la_carga_el_tramo_se_repite_con_lo_guardado()
    {
        await SembrarAsync(ConMedicionActiva());
        var otroEnCartera = Guid.NewGuid();
        var cartera = Doble.De<IAlcanceDatosService>((IReadOnlyList<Guid>)new[] { _clienteEmpresarialEnCartera, otroEnCartera });
        var reasignado = new AlLeerLaTabla("Conversaciones", () => ReasignarDesdeOtroCircuitoAsync(otroEnCartera), lectura: 2);
        await using var circuito = CrearContexto(Tenant, [reasignado], []);
        var guardados = 0;
        circuito.SavingChanges += (_, _) => guardados++;

        var resultado = await RegistrarTramoAsync(circuito, segundos: 60, cartera);

        reasignado.Hecho.Should().BeTrue("control: se reasigna entre las dos lecturas");
        resultado.EsExitoso.Should().BeTrue();
        guardados.Should().Be(1, "control: el choque no salta al guardar");
        (await circuito.SaveChangesAsync()).Should().Be(0, "no queda nada pendiente en el circuito");
        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.RegistrosTiempoGestion.Select(r => r.ClienteId).ToListAsync()).Should().Equal([otroEnCartera], "se anota una vez, al de ahora");
    }

    [Theory]
    [InlineData(60, 1)]
    [InlineData(0, 0)]
    public async Task Sin_cambio_ajeno_el_tramo_se_anota_al_Cliente_empresarial_del_hilo_si_dura_algo(int segundos, int registros)
    {
        await SembrarAsync(ConMedicionActiva());
        await using var circuito = await CircuitoConElHiloAbiertoAsync();

        (await RegistrarTramoAsync(circuito, segundos)).EsExitoso.Should().BeTrue();

        (await circuito.SaveChangesAsync()).Should().Be(0, "no queda nada pendiente en el circuito");
        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.RegistrosTiempoGestion.Select(r => r.ClienteId).ToListAsync())
            .Should().Equal(Enumerable.Repeat<Guid?>(_clienteEmpresarialEnCartera, registros));
    }

    /// <summary>Un tramo de cero segundos no se anota, pero tampoco dice que existe un hilo que ya no se ve.</summary>
    [Theory]
    [InlineData(60)]
    [InlineData(0)]
    public async Task Con_el_hilo_ya_fuera_de_la_cartera_el_tramo_se_rechaza_dure_lo_que_dure(int segundos)
    {
        await SembrarAsync(ConMedicionActiva());
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        await ReasignarDesdeOtroCircuitoAsync(Guid.NewGuid());

        var resultado = await RegistrarTramoAsync(circuito, segundos);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("TiempoGestion.ConversacionNoEncontrada");
        (await circuito.SaveChangesAsync()).Should().Be(0, "no queda nada pendiente en el circuito");
        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.RegistrosTiempoGestion.AnyAsync()).Should().BeFalse();
    }

    private static ParametroSistema ConMedicionActiva()
    {
        var parametros = new ParametroSistema(30, 7);
        parametros.ActualizarConfiguracionOperativa(new(8, 0), new(18, 0), 160, medicionTiempoActiva: true, 120, false);
        return parametros;
    }

    private Task<Result> RegistrarTramoAsync(CaeManagerDbContext circuito, int segundos, IAlcanceDatosService? cartera = null) =>
        new RegistrarTramoGestionCommandHandler(
                new RegistroTiempoGestionRepository(circuito), new ConversacionRepository(circuito), circuito, cartera ?? Cartera,
                Doble.De<ICurrentUserService>(Guid.NewGuid()), circuito, circuito)
            .Handle(new(_conversacionId, DateTime.UtcNow.AddMinutes(-2), DateTime.UtcNow, segundos, default), CancellationToken.None);

    /// <summary>
    /// El correo responde al último entrante, también al automático: si llega de otra dirección mientras Vega redacta, el
    /// borrador saldría hacia ella. De la misma dirección no cambia nada.
    /// </summary>
    [Theory]
    [InlineData("Contacto@Ejemplo.es", true)]
    [InlineData("avisos@otra.es", false)]
    public async Task Si_mientras_Vega_redacta_cambia_el_destinatario_no_se_guarda_la_respuesta(string remitente, bool seGuarda)
    {
        await RecibirDesdeOtroCircuitoAsync("contacto@ejemplo.es", esAutomatico: false);
        await using var circuito = await CircuitoConElHiloAbiertoAsync();

        var resultado = await GenerarAsync(circuito, Cartera, new InvalidadorAlcanceInerte(),
            alRedactar: () => RecibirDesdeOtroCircuitoAsync(remitente, esAutomatico: true));

        if (seGuarda)
            resultado.EsExitoso.Should().BeTrue("control: el automático no cambia a quién se responde");
        else
            await DebeQuedarSoloLaAnteriorAsync(resultado, ConcurrenciaOptimista.Conflicto("esta conversación").Codigo);
    }

    private async Task RecibirDesdeOtroCircuitoAsync(string remitente, bool esAutomatico)
    {
        await using var otro = CrearContexto(_tenant);
        (await new ConversacionRepository(otro).ObtenerPorIdAsync(_conversacionId))!.AgregarMensaje(
            DireccionMensaje.Entrante, CanalConversacion.Correo, remitente, "Recibido", mensajeExternoId: $"externo-{Guid.NewGuid()}",
            esAutomatico: esAutomatico);
        await otro.SaveChangesAsync();
    }

    /// <summary>El acceso sigue: los dos Clientes empresariales están en la cartera. El texto se preparó para el primero.</summary>
    [Fact]
    public async Task Si_mientras_Vega_redacta_el_hilo_pasa_a_otro_Cliente_empresarial_de_la_cartera_no_se_guarda_la_respuesta()
    {
        await RecibirDesdeOtroCircuitoAsync("contacto@ejemplo.es", esAutomatico: false);
        var otroEnCartera = Guid.NewGuid();
        var cartera = Doble.De<IAlcanceDatosService>((IReadOnlyList<Guid>)new[] { _clienteEmpresarialEnCartera, otroEnCartera });
        await using var circuito = await CircuitoConElHiloAbiertoAsync();

        var resultado = await GenerarAsync(circuito, cartera, new InvalidadorAlcanceInerte(),
            alRedactar: () => ReasignarDesdeOtroCircuitoAsync(otroEnCartera));

        await DebeQuedarSoloLaAnteriorAsync(resultado, ConcurrenciaOptimista.Conflicto("esta conversación").Codigo);
    }

    /// <summary>Reasignado antes de empezar, la Gestión nace sin origen y el ítem no se toca, como con un Id que no existe.</summary>
    [Fact]
    public async Task Las_Gestiones_nacen_sin_origen_si_el_hilo_ya_salio_de_la_cartera()
    {
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        var crear = await PrepararGestionesAsync(circuito);
        await ReasignarDesdeOtroCircuitoAsync(Guid.NewGuid());

        (await crear()).EsExitoso.Should().BeTrue();

        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.Gestiones.SingleAsync()).MensajeOrigenId.Should().BeNull();
        (await comprobacion.DetallesSugerenciaGestionCorreo.SingleAsync()).Resuelta.Should().BeFalse();
    }

    /// <summary>Origen e ítem en el mismo hilo: se exige la versión de la única instancia rastreada.</summary>
    [Fact]
    public async Task Sin_cambio_ajeno_la_Gestion_nace_con_su_origen_y_el_item_se_resuelve()
    {
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        var crear = await PrepararGestionesAsync(circuito);

        (await crear()).EsExitoso.Should().BeTrue();

        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.Gestiones.SingleAsync()).MensajeOrigenId.Should().Be(_mensajeEntranteId);
        (await comprobacion.DetallesSugerenciaGestionCorreo.SingleAsync()).Resuelta.Should().BeTrue();
    }

    /// <summary>La Bandeja envía solo el ítem sugerido, sin mensaje de origen: su hilo también frena el guardado.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_el_hilo_se_reasigna_en_el_propio_guardado_no_se_crean_las_Gestiones(bool conMensajeDeOrigen)
    {
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        var crear = await PrepararGestionesAsync(circuito, conMensajeDeOrigen);

        await DebeFrenarloLaVersionAsync(circuito, crear);

        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.Gestiones.AnyAsync()).Should().BeFalse();
        (await comprobacion.DetallesSugerenciaGestionCorreo.SingleAsync()).Resuelta.Should().BeFalse();
    }

    /// <summary>El mensaje de origen es de un hilo y el ítem de otro: cualquiera de los dos que se reasigne frena el guardado.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_dos_hilos_distintos_reasignar_cualquiera_en_el_propio_guardado_frena_las_Gestiones(bool elDeOrigen)
    {
        var (origen, mensajeId) = await SembrarOtroHiloAsync();
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        var crear = await PrepararGestionesAsync(circuito, mensajeDeOtroHilo: mensajeId);

        await DebeFrenarloLaVersionAsync(circuito, crear, () => ReasignarDesdeOtroCircuitoAsync(elDeOrigen ? origen.Id : _conversacionId, Guid.NewGuid()));

        await DebeSeguirSinGestionesAsync();
    }

    /// <summary>
    /// Vincular mueve los mensajes: al cargar el segundo hilo se suelta el primero. Exigir su versión lo vuelve a seguir con la
    /// que se autorizó, así que el guardado se frena igual.
    /// </summary>
    [Fact]
    public async Task Si_el_hilo_de_origen_se_vincula_al_del_item_entre_las_dos_cargas_no_se_crean_las_Gestiones()
    {
        var (origen, mensajeId) = await SembrarOtroHiloAsync();
        var vinculado = new AlLeerLaTabla("DetallesSugerenciaGestionCorreo", () => VincularAlHiloAsync(origen.Id));
        await using var circuito = CrearContexto(Tenant, [vinculado], []);
        var crear = await PrepararGestionesAsync(circuito, mensajeDeOtroHilo: mensajeId);

        await crear.Should().ThrowAsync<DbUpdateConcurrencyException>("la Gestión quedaría atada a un hilo que no es el autorizado");

        vinculado.Hecho.Should().BeTrue("control: se vincula entre las dos cargas");
        (await circuito.SaveChangesAsync()).Should().Be(0, "no queda nada pendiente en el circuito");
        await DebeSeguirSinGestionesAsync();
    }

    /// <summary>
    /// El Id del hilo sale de una lectura del mensaje y el hilo se carga en otra. Si entre las dos se vincula, lo que se carga
    /// es un hilo que ya no tiene el mensaje, con la versión posterior al traslado: comparar esa versión al guardar no lo delata.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_el_mensaje_se_traslada_entre_leer_su_hilo_y_cargarlo_no_se_crean_las_Gestiones(bool elDeOrigen)
    {
        var (origen, mensajeId) = await SembrarOtroHiloAsync();
        var trasladado = new AlLeerLaTabla("Conversaciones", () => VincularAlHiloAsync(origen.Id));
        await using var circuito = CrearContexto(Tenant, [trasladado], []);
        var crear = await PrepararGestionesAsync(
            circuito, conMensajeDeOrigen: false, mensajeDeOtroHilo: elDeOrigen ? mensajeId : null, mensajeDelItem: elDeOrigen ? null : mensajeId);

        var resultado = await crear();

        await DebeDarConflictoPorElTrasladoAsync(circuito, trasladado, mensajeId, resultado);
        await DebeSeguirSinGestionesAsync();
    }

    [Fact]
    public async Task Si_el_mensaje_se_traslada_entre_leer_su_hilo_y_cargarlo_no_se_descarta_la_sugerencia_de_Gestion()
    {
        var (origen, mensajeId) = await SembrarOtroHiloAsync();
        var sugerencia = new SugerenciaGestionCorreo(mensajeId, "Resumen", 90);
        var detalle = sugerencia.AgregarDetalle(Guid.NewGuid(), Guid.NewGuid(), 90, 90);
        await SembrarAsync(sugerencia);
        var trasladado = new AlLeerLaTabla("Conversaciones", () => VincularAlHiloAsync(origen.Id));
        await using var circuito = CrearContexto(Tenant, [trasladado], []);

        var resultado = await new DescartarSugerenciaGestionCorreoCommandHandler(
                new DetalleSugerenciaGestionCorreoRepository(circuito), circuito, new ConversacionRepository(circuito), Cartera,
                Doble.De<ICurrentUserService>(Guid.NewGuid()), circuito, circuito)
            .Handle(new(detalle.Id), CancellationToken.None);

        await DebeDarConflictoPorElTrasladoAsync(circuito, trasladado, mensajeId, resultado);
        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.DetallesSugerenciaGestionCorreo.SingleAsync()).Resuelta.Should().BeFalse();
    }

    [Fact]
    public async Task Si_el_mensaje_se_traslada_entre_leer_su_hilo_y_cargarlo_no_se_descarta_la_sugerencia_de_Visita()
    {
        var (origen, mensajeId) = await SembrarOtroHiloAsync();
        var sugerencia = new SugerenciaVisitaCorreo(mensajeId, Guid.NewGuid(), new DateOnly(2026, 12, 1), null, "Pide visita", 90, 90, 90);
        await SembrarAsync(sugerencia);
        var trasladado = new AlLeerLaTabla("Conversaciones", () => VincularAlHiloAsync(origen.Id));
        await using var circuito = CrearContexto(Tenant, [trasladado], []);

        var resultado = await new DescartarSugerenciaVisitaCorreoCommandHandler(
                new SugerenciaVisitaCorreoRepository(circuito), circuito, new ConversacionRepository(circuito), Cartera,
                Doble.De<ICurrentUserService>(Guid.NewGuid()), circuito)
            .Handle(new(sugerencia.Id), CancellationToken.None);

        await DebeDarConflictoPorElTrasladoAsync(circuito, trasladado, mensajeId, resultado);
        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.SugerenciasVisitaCorreo.SingleAsync()).Resuelta.Should().BeFalse();
    }

    [Fact]
    public async Task Si_el_mensaje_se_traslada_entre_leer_su_hilo_y_cargarlo_no_se_confirma_el_ruido()
    {
        var (origen, mensajeId) = await SembrarOtroHiloAsync();
        await SembrarAsync(new ClasificacionRuidoMensaje(mensajeId, esNotificacionAutomatica: true, proveedorPlataformaCaeId: null));
        var trasladado = new AlLeerLaTabla("Conversaciones", () => VincularAlHiloAsync(origen.Id));
        await using var circuito = CrearContexto(Tenant, [trasladado], []);

        var resultado = await new ConfirmarClasificacionRuidoMensajeCommandHandler(
                new ClasificacionRuidoMensajeRepository(circuito), new ClasificacionRuidoDetalleGestionRepository(circuito), circuito,
                new ConversacionRepository(circuito), Cartera, circuito, circuito)
            .Handle(new(mensajeId), CancellationToken.None);

        await DebeDarConflictoPorElTrasladoAsync(circuito, trasladado, mensajeId, resultado);
        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.ClasificacionesRuidoMensaje.SingleAsync()).ConfirmadaManualmente.Should().BeFalse();
    }

    private async Task DebeDarConflictoPorElTrasladoAsync(
        CaeManagerDbContext circuito, AlLeerLaTabla trasladado, Guid mensajeId, Result resultado)
    {
        trasladado.Hecho.Should().BeTrue("control: el traslado ocurre al cargar el hilo");
        await using (var comprobacion = CrearContexto(_tenant))
            (await comprobacion.Mensajes.SingleAsync(m => m.Id == mensajeId)).ConversacionId.Should().Be(_conversacionId, "control: el traslado consta");
        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(ConcurrenciaOptimista.Conflicto("esta conversación"));
        (await circuito.SaveChangesAsync()).Should().Be(0, "no queda nada pendiente en el circuito");
    }

    /// <summary>
    /// El origen ya estaba Cerrado y sus mensajes son más antiguos que los del hilo del ítem: vincularlo solo cambia de sitio
    /// los mensajes. La Gestión nacería del mensaje de un hilo que ya no lo tiene.
    /// </summary>
    [Fact]
    public async Task Si_un_hilo_de_origen_ya_Cerrado_se_vincula_en_el_propio_guardado_no_se_crean_las_Gestiones()
    {
        var origen = Conversacion.CrearWhatsApp(Telefono, Guid.NewGuid(), _clienteEmpresarialEnCartera, null);
        var mensajeId = origen.AgregarMensaje(
            DireccionMensaje.Entrante, CanalConversacion.WhatsApp, Telefono, "Falta un documento", DateTime.UtcNow.AddDays(-5)).Id;
        origen.CambiarEstado(EstadoConversacion.Cerrada).EsExitoso.Should().BeTrue();
        await SembrarAsync(origen);
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        var crear = await PrepararGestionesAsync(circuito, mensajeDeOtroHilo: mensajeId);

        await DebeFrenarloLaVersionAsync(circuito, crear, () => VincularAlHiloAsync(origen.Id));

        await using (var comprobacion = CrearContexto(_tenant))
            (await comprobacion.Mensajes.SingleAsync(m => m.Id == mensajeId)).ConversacionId.Should().Be(_conversacionId, "control: el traslado consta");
        await DebeSeguirSinGestionesAsync();
    }

    private async Task DebeSeguirSinGestionesAsync()
    {
        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.Gestiones.AnyAsync()).Should().BeFalse();
        (await comprobacion.DetallesSugerenciaGestionCorreo.SingleAsync()).Resuelta.Should().BeFalse();
    }

    /// <summary>De WhatsApp: es el único canal que <c>VincularConversacionCommand</c> admite de origen.</summary>
    private async Task<(Conversacion Hilo, Guid MensajeId)> SembrarOtroHiloAsync()
    {
        var hilo = Conversacion.CrearWhatsApp(Telefono, Guid.NewGuid(), _clienteEmpresarialEnCartera, null);
        var mensaje = hilo.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.WhatsApp, Telefono, "Falta un documento");
        await SembrarAsync(hilo);
        return (hilo, mensaje.Id);
    }

    /// <summary>Lo que guarda <c>VincularConversacionCommand</c>, con el hilo de la prueba de destino.</summary>
    private async Task VincularAlHiloAsync(Guid origenId)
    {
        await using var otro = CrearContexto(_tenant);
        var repositorio = new ConversacionRepository(otro);
        var origen = (await repositorio.ObtenerPorIdAsync(origenId))!;
        if (origen.Estado != EstadoConversacion.Cerrada)
            origen.CambiarEstado(EstadoConversacion.Cerrada).EsExitoso.Should().BeTrue();
        (await repositorio.ObtenerPorIdAsync(_conversacionId))!.AbsorberMensajesDe(origen);
        otro.Add(new EventoConversacion(_conversacionId, TipoEventoConversacion.ConversacionVinculada, origenId, DateTime.UtcNow));
        await otro.SaveChangesAsync();
    }

    /// <summary>Lo que hace otra persona justo antes de una lectura del circuito que toca la tabla: la primera, si no se dice otra.</summary>
    private sealed class AlLeerLaTabla(string tabla, Func<Task> accion, int lectura = 1) : DbCommandInterceptor
    {
        private int _lecturas;

        public bool Hecho { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!Hecho && command.CommandText.Contains($"\"{tabla}\"", StringComparison.Ordinal) && ++_lecturas == lectura)
            {
                Hecho = true;
                await accion();
            }
            return result;
        }
    }

    /// <summary>Crear las Gestiones de un ítem sugerido en el hilo, con su Trabajador y su Centro dentro de la cartera.</summary>
    private async Task<Func<Task<Result<ResultadoCrearGestionesDto>>>> PrepararGestionesAsync(
        CaeManagerDbContext circuito, bool conMensajeDeOrigen = true, Guid? mensajeDeOtroHilo = null, Guid? mensajeDelItem = null)
    {
        var (trabajadorId, centroId) = (Guid.NewGuid(), Guid.NewGuid());
        var tipo = new TipoDocumento("Formación en altura", 12, false, 1, AmbitoAplicacion.Trabajador);
        var sugerencia = new SugerenciaGestionCorreo(mensajeDelItem ?? _mensajeEntranteId, "Resumen", 90);
        var detalle = sugerencia.AgregarDetalle(trabajadorId, tipo.Id, 90, 90);
        await SembrarAsync(sugerencia);
        await SembrarAsync(new Asignacion(trabajadorId, centroId, new DateOnly(2026, 1, 1)));
        var cartera = Doble.De<IAlcanceDatosService>((IReadOnlyList<Guid>)new[] { _clienteEmpresarialEnCartera, trabajadorId, centroId });

        return () => new CrearGestionesParaTrabajadorCommandHandler(
                circuito, Doble.De<ITipoDocumentoRepository>(tipo), new GestionRepository(circuito),
                new DetalleSugerenciaGestionCorreoRepository(circuito), circuito, new ConversacionRepository(circuito), cartera,
                Doble.De<ICurrentUserService>(Guid.NewGuid()), circuito, circuito)
            .Handle(new(trabajadorId, tipo.Id, detalle.Id, mensajeDeOtroHilo ?? (conMensajeDeOrigen ? _mensajeEntranteId : null)), CancellationToken.None);
    }

    [Fact]
    public async Task Si_mientras_Vega_redacta_el_hilo_sale_de_la_cartera_no_se_guarda_la_respuesta()
    {
        await RecibirDesdeOtroCircuitoAsync("contacto@ejemplo.es", esAutomatico: false);
        await using var circuito = await CircuitoConElHiloAbiertoAsync();

        var resultado = await GenerarAsync(circuito, Cartera, new InvalidadorAlcanceInerte(),
            alRedactar: () => ReasignarDesdeOtroCircuitoAsync(Guid.NewGuid()));

        await DebeQuedarSoloLaAnteriorAsync(resultado);
    }

    /// <summary>El hilo no cambia: cambia la cartera, y el circuito la tiene memoizada de la primera comprobación.</summary>
    [Fact]
    public async Task Si_mientras_Vega_redacta_se_retira_la_cartera_memoizada_no_se_guarda_la_respuesta()
    {
        await RecibirDesdeOtroCircuitoAsync("contacto@ejemplo.es", esAutomatico: false);
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        var (alcance, memoria) = AlcanceMemoizado.Crear(Cartera);

        var resultado = await GenerarAsync(circuito, alcance, memoria, alRedactar: () =>
        {
            memoria.EnLaBase = Doble.De<IAlcanceDatosService>((IReadOnlyList<Guid>)Array.Empty<Guid>());
            return Task.CompletedTask;
        });

        await DebeQuedarSoloLaAnteriorAsync(resultado);
    }

    [Fact]
    public async Task Con_el_hilo_en_la_cartera_la_respuesta_de_Vega_se_guarda()
    {
        await RecibirDesdeOtroCircuitoAsync("contacto@ejemplo.es", esAutomatico: false);
        await using var circuito = await CircuitoConElHiloAbiertoAsync();

        var resultado = await GenerarAsync(circuito, Cartera, new InvalidadorAlcanceInerte(), alRedactar: () => Task.CompletedTask);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().NotBe(_sugerencia.Id, "un nuevo entrante requiere una nueva propuesta");
        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.RespuestasSugeridas.SingleAsync(r => r.Id == resultado.Valor)).Estado.Should().Be(EstadoRespuestaSugerida.Propuesta);
    }

    /// <summary>La carrera que queda entre decidir otra vez el acceso y guardar: la frena la versión de la conversación.</summary>
    [Fact]
    public async Task Si_el_hilo_se_reasigna_en_el_propio_guardado_no_se_guarda_la_respuesta()
    {
        // Sin otra que descartar: ese guardado va antes, y aquí no hay transacción que lo deshaga.
        await using (var siembra = CrearContexto(_tenant))
            await siembra.RespuestasSugeridas.ExecuteDeleteAsync();
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        var reasignada = false;
        circuito.SavingChanges += (_, _) =>
        {
            if (reasignada)
                return;
            reasignada = true;
            ReasignarDesdeOtroCircuitoAsync(Guid.NewGuid()).GetAwaiter().GetResult();
        };

        var resultado = await GenerarAsync(circuito, Cartera, new InvalidadorAlcanceInerte(),
            alRedactar: () => Task.CompletedTask, new TransaccionSinBaseDeDatos());

        reasignada.Should().BeTrue("control: el cambio ajeno ocurre al guardar");
        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(ConcurrenciaOptimista.Conflicto("esta conversación"));
        await using (var comprobacion = CrearContexto(_tenant))
            (await comprobacion.RespuestasSugeridas.CountAsync()).Should().Be(0);
        (await circuito.SaveChangesAsync()).Should().Be(0, "no queda nada pendiente en el circuito");
    }

    /// <summary>
    /// La respuesta sale hacia el último entrante. Un correo de otra dirección con la misma fecha que el que se leyó, y un Id que
    /// gana el desempate, cambia el destinatario sin mover ninguna fecha del hilo.
    /// </summary>
    [Fact]
    public async Task Si_en_el_propio_guardado_llega_un_correo_de_otra_direccion_con_la_misma_fecha_no_se_guarda_la_respuesta()
    {
        DateTime fecha;
        await using (var siembra = CrearContexto(_tenant))
        {
            // Sin otra que descartar: ese guardado va antes, y aquí no hay transacción que lo deshaga.
            await siembra.RespuestasSugeridas.ExecuteDeleteAsync();
            // Solo se responde a un correo con identificador del proveedor.
            await siembra.Mensajes.Where(m => m.Id == _mensajeEntranteId)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.MensajeExternoId, "externo-inicial"));
            fecha = (await siembra.Mensajes.SingleAsync(m => m.Id == _mensajeEntranteId)).FechaUtc;
        }
        (await DestinatarioAsync()).Should().Be("contacto@ejemplo.es", "control: es a quien se respondería al empezar");
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        var recibido = false;
        circuito.SavingChanges += (_, _) =>
        {
            if (recibido)
                return;
            recibido = true;
            RecibirAsync().GetAwaiter().GetResult();
        };

        var resultado = await GenerarAsync(circuito, Cartera, new InvalidadorAlcanceInerte(),
            alRedactar: () => Task.CompletedTask, new TransaccionSinBaseDeDatos());

        recibido.Should().BeTrue("control: el correo llega al guardar");
        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(ConcurrenciaOptimista.Conflicto("esta conversación"));
        await using (var comprobacion = CrearContexto(_tenant))
            (await comprobacion.RespuestasSugeridas.CountAsync()).Should().Be(0);
        (await DestinatarioAsync()).Should().Be("avisos@otra.es", "control: el correo cambia a quién se respondería");
        (await circuito.SaveChangesAsync()).Should().Be(0, "no queda nada pendiente en el circuito");

        // La misma elección que el envío: ver ResponderConversacionCommand.
        async Task<string?> DestinatarioAsync()
        {
            await using var lectura = CrearContexto(_tenant);
            var mensajes = await lectura.Mensajes.AsNoTracking().Where(m => m.ConversacionId == _conversacionId).ToListAsync();
            return UltimoMensajeEntrante.Elegir(mensajes.AsQueryable().AQuienResponderia())?.Remitente;
        }

        async Task RecibirAsync()
        {
            await using var otro = CrearContexto(_tenant);
            (await new ConversacionRepository(otro).ObtenerPorIdAsync(_conversacionId))!.AgregarMensaje(
                DireccionMensaje.Entrante, CanalConversacion.Correo, "avisos@otra.es", "Recibido", fecha, mensajeExternoId: "externo-posterior",
                mensajeId: Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"));
            await otro.SaveChangesAsync();
        }
    }

    /// <summary>
    /// Vincular se lleva el mensaje al que se responde y, reabierta la conversación, otro ocupa su lugar: hay los mismos
    /// mensajes que al empezar, pero la respuesta es para uno que ya no está en ella.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_mientras_Vega_redacta_el_mensaje_de_origen_se_va_a_otro_hilo_no_se_guarda_la_respuesta(bool seTraslada)
    {
        var (origen, mensajeId) = await SembrarOtroHiloAsync();
        await using var circuito = CrearContexto(_tenant);
        await circuito.Conversaciones.SingleAsync(c => c.Id == origen.Id);

        var resultado = await GenerarAsync(circuito, Cartera, new InvalidadorAlcanceInerte(),
            alRedactar: () => seTraslada ? TrasladarYRecibirOtroAsync() : Task.CompletedTask);

        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.Mensajes.SingleAsync(m => m.ConversacionId == origen.Id)).Id.Equals(mensajeId)
            .Should().Be(!seTraslada, "control: sigue habiendo un mensaje, el de antes o el que ocupa su lugar");
        resultado.EsExitoso.Should().Be(!seTraslada);
        if (seTraslada)
            resultado.Error.Codigo.Should().Be("Sugerencia.NoProcede");
        (await comprobacion.RespuestasSugeridas.CountAsync(r => r.ConversacionId == origen.Id)).Should().Be(seTraslada ? 0 : 1);
        (await circuito.SaveChangesAsync()).Should().Be(0, "no queda nada pendiente en el circuito");

        async Task TrasladarYRecibirOtroAsync()
        {
            await VincularAlHiloAsync(origen.Id);
            await using var otro = CrearContexto(_tenant);
            var reabierta = (await new ConversacionRepository(otro).ObtenerPorIdAsync(origen.Id))!;
            reabierta.CambiarEstado(EstadoConversacion.Abierta).EsExitoso.Should().BeTrue();
            reabierta.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.WhatsApp, Telefono, "Otra pregunta");
            await otro.SaveChangesAsync();
        }
    }

    /// <summary>
    /// Por qué no basta el token <c>Version</c>: frena el UPDATE de una entidad de antes de la reasignación, pero si el
    /// Command no cambia nada en esa fila no hay UPDATE, no se compara y el guardado termina bien.
    /// </summary>
    [Fact]
    public async Task El_token_Version_solo_frena_la_entidad_antigua_si_su_fila_cambia()
    {
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        await ReasignarDesdeOtroCircuitoAsync(Guid.NewGuid());
        var antigua = circuito.Conversaciones.Local.Single();

        antigua.AsignarCliente(_clienteEmpresarialEnCartera);
        (await circuito.SaveChangesAsync()).Should().Be(0, "ya era su Cliente empresarial: no hay UPDATE que comparar");

        antigua.AsignarCliente(Guid.NewGuid());
        await circuito.Invoking(c => c.SaveChangesAsync()).Should().ThrowAsync<DbUpdateConcurrencyException>();
    }

    private static Task<Result<Guid>> GenerarAsync(
        CaeManagerDbContext circuito, IAlcanceDatosService alcance, IInvalidadorAlcance invalidador, Func<Task> alRedactar,
        ITransaccionDeComando? transaccion = null) =>
        new GenerarRespuestaSugeridaCommandHandler(
                circuito, new ConversacionRepository(circuito), new RespuestaSugeridaRepository(circuito), null!, new Redaccion(alRedactar),
                Doble.De<IInstruccionTratamientoIaService>(), new TenantActualAmbiental { TenantId = Guid.NewGuid() }, alcance,
                Doble.De<ICurrentUserService>(Guid.NewGuid()), transaccion ?? new TransaccionDeComando(circuito, invalidador), circuito, circuito)
            .Handle(new(circuito.Conversaciones.Local.Single().Id), CancellationToken.None);

    private async Task SembrarAsync(object entidad)
    {
        await using var siembra = CrearContexto(_tenant);
        siembra.Add(entidad);
        await siembra.SaveChangesAsync();
    }

    /// <summary>Reasigna el hilo justo al guardar. ConcurrenciaBehavior convierte la excepción en el conflicto de siempre.</summary>
    private async Task DebeFrenarloLaVersionAsync(CaeManagerDbContext circuito, Func<Task> comando, Func<Task>? cambioAjeno = null)
    {
        var reasignada = false;
        circuito.SavingChanges += (_, _) =>
        {
            if (reasignada)
                return;
            reasignada = true;
            (cambioAjeno?.Invoke() ?? ReasignarDesdeOtroCircuitoAsync(Guid.NewGuid())).GetAwaiter().GetResult();
        };

        await comando.Should().ThrowAsync<DbUpdateConcurrencyException>();

        reasignada.Should().BeTrue("control: el cambio ajeno ocurre al guardar");
        (await circuito.SaveChangesAsync()).Should().Be(0, "no queda nada pendiente en el circuito");
    }

    private async Task DebeQuedarSoloLaAnteriorAsync(Result<Guid> resultado, string codigo = "Conversacion.NoEncontrada")
    {
        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(codigo);
        await using var comprobacion = CrearContexto(_tenant);
        var guardada = await comprobacion.RespuestasSugeridas.SingleAsync();
        guardada.Id.Should().Be(_sugerencia.Id);
        guardada.Estado.Should().Be(EstadoRespuestaSugerida.Propuesta, "tampoco se descarta la que había");
    }

    private sealed class Redaccion(Func<Task> alRedactar) : IRedaccionRespuestaIa
    {
        public async Task<Result<string>> RedactarAsync(
            string asunto, string cuerpoUltimoEntrante, CancellationToken cancellationToken = default)
        {
            await alRedactar();
            return Result.Exito("Buenos días");
        }
    }

    /// <summary>Guarda la primera respuesta hasta que la invalidan, como el alcance de un circuito.</summary>
    public class AlcanceMemoizado : DispatchProxy, IInvalidadorAlcance
    {
        private IAlcanceDatosService? _memoizado;

        public IAlcanceDatosService EnLaBase { get; set; } = null!;

        public static (IAlcanceDatosService Alcance, AlcanceMemoizado Memoria) Crear(IAlcanceDatosService inicial)
        {
            var alcance = Create<IAlcanceDatosService, AlcanceMemoizado>();
            var memoria = (AlcanceMemoizado)(object)alcance;
            memoria.EnLaBase = inicial;
            return (alcance, memoria);
        }

        public void Invalidar() => _memoizado = null;

        protected override object? Invoke(MethodInfo? metodo, object?[]? argumentos) =>
            metodo!.Invoke(_memoizado ??= EnLaBase, argumentos);
    }
}
