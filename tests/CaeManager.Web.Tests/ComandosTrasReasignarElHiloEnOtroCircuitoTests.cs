using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.AplicarMacro;
using CaeManager.Application.Comunicaciones.Commands.ConfirmarClasificacionRuidoMensaje;
using CaeManager.Application.Comunicaciones.Commands.DescartarSugerenciaGestion;
using CaeManager.Application.Comunicaciones.Commands.GenerarRespuestaSugerida;
using CaeManager.Application.Cumplimiento;
using CaeManager.Application.Gestiones.Commands.CrearGestionesParaTrabajador;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Doble = CaeManager.Web.Tests.LecturasTrasUnCambioDeOtroCircuitoTests.Doble;

namespace CaeManager.Web.Tests;

/// <summary>
/// Los Commands de Comunicaciones deciden el acceso con las anclas que el hilo tiene en la base, aunque el circuito lo
/// tenga rastreado de antes de una reasignación; y el que tarda (Vega) lo decide otra vez antes de guardar.
/// </summary>
public class ComandosTrasReasignarElHiloEnOtroCircuitoTests : HiloReasignadoEnOtroCircuito
{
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

    /// <summary>El acceso sigue: los dos Clientes empresariales están en la cartera. El texto se preparó para el primero.</summary>
    [Fact]
    public async Task Si_mientras_Vega_redacta_el_hilo_pasa_a_otro_Cliente_empresarial_de_la_cartera_no_se_guarda_la_respuesta()
    {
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

    /// <summary>Crear las Gestiones de un ítem sugerido en el hilo, con su Trabajador y su Centro dentro de la cartera.</summary>
    private async Task<Func<Task<Result<ResultadoCrearGestionesDto>>>> PrepararGestionesAsync(
        CaeManagerDbContext circuito, bool conMensajeDeOrigen = true)
    {
        var (trabajadorId, centroId) = (Guid.NewGuid(), Guid.NewGuid());
        var tipo = new TipoDocumento("Formación en altura", 12, false, 1, AmbitoAplicacion.Trabajador);
        var sugerencia = new SugerenciaGestionCorreo(_mensajeEntranteId, "Resumen", 90);
        var detalle = sugerencia.AgregarDetalle(trabajadorId, tipo.Id, 90, 90);
        await SembrarAsync(sugerencia);
        await SembrarAsync(new Asignacion(trabajadorId, centroId, new DateOnly(2026, 1, 1)));
        var cartera = Doble.De<IAlcanceDatosService>((IReadOnlyList<Guid>)new[] { _clienteEmpresarialEnCartera, trabajadorId, centroId });

        return () => new CrearGestionesParaTrabajadorCommandHandler(
                circuito, Doble.De<ITipoDocumentoRepository>(tipo), new GestionRepository(circuito),
                new DetalleSugerenciaGestionCorreoRepository(circuito), circuito, new ConversacionRepository(circuito), cartera,
                Doble.De<ICurrentUserService>(Guid.NewGuid()), circuito, circuito)
            .Handle(new(trabajadorId, tipo.Id, detalle.Id, conMensajeDeOrigen ? _mensajeEntranteId : null), CancellationToken.None);
    }

    [Fact]
    public async Task Si_mientras_Vega_redacta_el_hilo_sale_de_la_cartera_no_se_guarda_la_respuesta()
    {
        await using var circuito = await CircuitoConElHiloAbiertoAsync();

        var resultado = await GenerarAsync(circuito, Cartera, new InvalidadorAlcanceInerte(),
            alRedactar: () => ReasignarDesdeOtroCircuitoAsync(Guid.NewGuid()));

        await DebeQuedarSoloLaAnteriorAsync(resultado);
    }

    /// <summary>El hilo no cambia: cambia la cartera, y el circuito la tiene memoizada de la primera comprobación.</summary>
    [Fact]
    public async Task Si_mientras_Vega_redacta_se_retira_la_cartera_memoizada_no_se_guarda_la_respuesta()
    {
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
        await using var circuito = await CircuitoConElHiloAbiertoAsync();

        var resultado = await GenerarAsync(circuito, Cartera, new InvalidadorAlcanceInerte(), alRedactar: () => Task.CompletedTask);

        resultado.EsExitoso.Should().BeTrue();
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
    private async Task DebeFrenarloLaVersionAsync(CaeManagerDbContext circuito, Func<Task> comando)
    {
        var reasignada = false;
        circuito.SavingChanges += (_, _) =>
        {
            if (reasignada)
                return;
            reasignada = true;
            ReasignarDesdeOtroCircuitoAsync(Guid.NewGuid()).GetAwaiter().GetResult();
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
