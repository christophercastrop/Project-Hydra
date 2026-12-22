using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.AsignarClienteConversacion;
using CaeManager.Application.Comunicaciones.Commands.AsignarEjecutivoConversacion;
using CaeManager.Application.Comunicaciones.Commands.CambiarEstadoConversacion;
using CaeManager.Application.Comunicaciones.Commands.CambiarPrioridadConversacion;
using CaeManager.Application.Comunicaciones.Commands.DescartarRecordatorioConversacion;
using CaeManager.Application.Comunicaciones.Commands.RestaurarRecordatorioConversacion;
using CaeManager.Application.Comunicaciones.Commands.VincularConversacion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using AlcanceMemoizado = CaeManager.Web.Tests.ComandosTrasReasignarElHiloEnOtroCircuitoTests.AlcanceMemoizado;
using Doble = CaeManager.Web.Tests.LecturasTrasUnCambioDeOtroCircuitoTests.Doble;

namespace CaeManager.Web.Tests;

/// <summary>
/// Los Commands que escriben en una conversación, o en su recordatorio, deciden el acceso con lo guardado aunque el
/// circuito la tenga rastreada de antes, y no escriben sobre una copia antigua (issue #757).
/// </summary>
public class EscriturasTrasReasignarElHiloEnOtroCircuitoTests : HiloReasignadoEnOtroCircuito
{
    private const string Descartar = "Descartar el recordatorio";
    private const string Restaurar = "Restaurar el recordatorio";
    private const string AsignarElMismoCliente = "Asignar el Cliente empresarial que ya tenía";
    private const string AsignarOtroCliente = "Asignar otro Cliente empresarial";
    private const string AsignarEjecutivo = "Asignar ejecutivo";
    private const string CambiarEstado = "Cambiar el estado";
    private const string CambiarPrioridad = "Cambiar la prioridad";
    private const string VincularOrigen = "Vincular, cambia el origen";
    private const string VincularDestino = "Vincular, cambia el destino";

    private readonly Guid _otroClienteEmpresarialEnCartera = Guid.NewGuid();
    private Guid _whatsAppId;
    private Guid _propuestaId;

    /// <summary>Los que modifican la conversación; los del recordatorio solo modifican la propuesta.</summary>
    private static readonly string[] SobreLaConversacion =
        [AsignarElMismoCliente, AsignarOtroCliente, AsignarEjecutivo, CambiarEstado, CambiarPrioridad, VincularOrigen, VincularDestino];

    public static TheoryData<string> ModificanLaConversacion => new(SobreLaConversacion);

    public static TheoryData<string> Todos => new([Descartar, Restaurar, .. SobreLaConversacion]);

    [Theory]
    [MemberData(nameof(Todos))]
    public async Task Control_con_la_conversacion_en_la_cartera_el_Command_escribe(string comando)
    {
        await using var circuito = await AbrirAsync(comando);
        var antes = await FotoAsync();

        (await EjecutarAsync(comando, circuito, CarteraDeDos)).EsExitoso.Should().BeTrue();

        (await FotoAsync()).Should().NotEqual(antes);
    }

    [Theory]
    [MemberData(nameof(Todos))]
    public async Task Reasignada_fuera_de_la_cartera_responde_como_si_no_existiera_y_no_escribe(string comando)
    {
        await using var circuito = await AbrirAsync(comando);
        await CambiarDesdeOtroCircuitoAsync(comando, c => c.AsignarCliente(Guid.NewGuid()));
        var antes = await FotoAsync();

        var resultado = await EjecutarAsync(comando, circuito, CarteraDeDos);

        await DebeSerNoEncontradaAsync(comando, resultado, antes);
    }

    /// <summary>La conversación no cambia: cambia la cartera, que el circuito tiene memoizada hasta que empieza el Command.</summary>
    [Theory]
    [InlineData(Descartar)]
    [InlineData(Restaurar)]
    [InlineData(AsignarOtroCliente)]
    [InlineData(AsignarEjecutivo)]
    [InlineData(CambiarEstado)]
    [InlineData(CambiarPrioridad)]
    [InlineData(VincularOrigen)]
    public async Task Con_la_cartera_retirada_responde_como_si_no_existiera_y_no_escribe(string comando)
    {
        await using var circuito = await AbrirAsync(comando);
        // Cambiar el Cliente empresarial comprueba antes el de destino; con él en la cartera, decide la conversación.
        Guid[] queda = comando == AsignarOtroCliente ? [_otroClienteEmpresarialEnCartera] : [];
        var (alcance, memoria) = AlcanceMemoizado.Crear(CarteraDeDos);
        await alcance.ConversacionVisibleAsync(_clienteEmpresarialEnCartera, null, null);
        memoria.EnLaBase = Doble.De<IAlcanceDatosService>((IReadOnlyList<Guid>)queda);
        // Lo que hace InvalidacionAlcanceBehavior antes de cada Command.
        memoria.Invalidar();
        var antes = await FotoAsync();

        var resultado = await EjecutarAsync(comando, circuito, alcance);

        await DebeSerNoEncontradaAsync(comando, resultado, antes);
    }

    /// <summary>Sigue en la cartera, pero otra persona la guardó: conflicto, y el reintento ya parte de lo guardado.</summary>
    [Theory]
    [MemberData(nameof(ModificanLaConversacion))]
    public async Task Si_otra_persona_la_guardo_responde_conflicto_no_escribe_y_el_reintento_funciona(string comando)
    {
        await using var circuito = await AbrirAsync(comando);
        var ejecutivo = Guid.NewGuid();
        await CambiarDesdeOtroCircuitoAsync(comando, c => c.Asignar(ejecutivo));
        var antes = await FotoAsync();

        var resultado = await EjecutarAsync(comando, circuito, CarteraDeDos);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await circuito.SaveChangesAsync()).Should().Be(0);
        (await FotoAsync()).Should().Equal(antes);

        (await EjecutarAsync(comando, circuito, CarteraDeDos)).EsExitoso.Should().BeTrue();
        if (comando != AsignarEjecutivo)
        {
            await using var comprobacion = CrearContexto(_tenant);
            (await comprobacion.Conversaciones.SingleAsync(c => c.Id == ConversacionQueCambia(comando)))
                .EjecutivoAsignadoId.Should().Be(ejecutivo, "el reintento no pisa lo que guardó la otra persona");
        }
    }

    /// <summary>
    /// La carrera entre comprobar y guardar: la frena el token Version cuando el Command cambia la fila de la conversación.
    /// Fuera quedan los que no la cambian: el recordatorio y volver a asignar el mismo Cliente empresarial.
    /// </summary>
    [Theory]
    [InlineData(AsignarOtroCliente)]
    [InlineData(AsignarEjecutivo)]
    [InlineData(CambiarEstado)]
    [InlineData(CambiarPrioridad)]
    [InlineData(VincularOrigen)]
    [InlineData(VincularDestino)]
    public async Task Reasignada_entre_la_comprobacion_y_el_guardado_el_token_Version_impide_escribir(string comando)
    {
        await using var circuito = await AbrirAsync(comando);
        IReadOnlyList<string>? antes = null;
        circuito.SavingChanges += (_, _) =>
        {
            CambiarDesdeOtroCircuitoAsync(comando, c => c.AsignarCliente(Guid.NewGuid())).GetAwaiter().GetResult();
            antes = FotoAsync().GetAwaiter().GetResult();
        };

        await FluentActions.Awaiting(() => EjecutarAsync(comando, circuito, CarteraDeDos))
            .Should().ThrowAsync<DbUpdateConcurrencyException>();

        antes.Should().NotBeNull();
        (await FotoAsync()).Should().Equal(antes);
    }

    [Fact]
    public async Task El_descarte_no_se_deshace_si_la_espera_termino_en_otro_circuito()
    {
        await using var circuito = await AbrirAsync(Restaurar);
        await CambiarDesdeOtroCircuitoAsync(Restaurar, c => c.CambiarEstado(EstadoConversacion.Abierta).EsExitoso.Should().BeTrue());

        var resultado = await EjecutarAsync(Restaurar, circuito, CarteraDeDos);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(PropuestaRecordatorioConversacion.ErrorEsperaTerminada);
    }

    private IAlcanceDatosService CarteraDeDos =>
        Doble.De<IAlcanceDatosService>((IReadOnlyList<Guid>)new[] { _clienteEmpresarialEnCartera, _otroClienteEmpresarialEnCartera });

    /// <summary>
    /// El hilo de correo espera respuesta y tiene un recordatorio propuesto; el de WhatsApp es del mismo Cliente empresarial
    /// y su mensaje es más reciente. El circuito devuelto los tiene cargados todos.
    /// </summary>
    private async Task<CaeManagerDbContext> AbrirAsync(string comando)
    {
        var ahora = DateTime.UtcNow;
        await using (var siembra = CrearContexto(_tenant))
        {
            var correo = await siembra.Conversaciones.SingleAsync(c => c.Id == _conversacionId);
            correo.CambiarEstado(EstadoConversacion.EsperandoRespuestaExterna, ahora.AddDays(-20)).EsExitoso.Should().BeTrue();
            var propuesta = PropuestaRecordatorioConversacion.ProponerSiCorresponde(correo, ahora, new CalendarioLaboralOperadorCae([]))!;
            if (comando == Restaurar)
                propuesta.Descartar(ahora).EsExitoso.Should().BeTrue();
            _propuestaId = propuesta.Id;

            var whatsApp = Conversacion.CrearWhatsApp("+34600000000", Guid.NewGuid(), _clienteEmpresarialEnCartera, null);
            whatsApp.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.WhatsApp, "+34600000000", "Hola", ahora.AddMinutes(5));
            _whatsAppId = whatsApp.Id;

            siembra.AddRange(propuesta, whatsApp);
            await siembra.SaveChangesAsync();
        }

        var circuito = CrearContexto(_tenant);
        (await circuito.Conversaciones.ToListAsync()).Should().HaveCount(2);
        await circuito.PropuestasRecordatorioConversacion.SingleAsync();
        return circuito;
    }

    /// <summary>La conversación del Command que otra persona cambia desde otro circuito.</summary>
    private Guid ConversacionQueCambia(string comando) =>
        comando is AsignarElMismoCliente or AsignarOtroCliente or VincularOrigen ? _whatsAppId : _conversacionId;

    private async Task CambiarDesdeOtroCircuitoAsync(string comando, Action<Conversacion> cambio)
    {
        var id = ConversacionQueCambia(comando);
        await using var otro = CrearContexto(_tenant);
        cambio(await otro.Conversaciones.SingleAsync(c => c.Id == id));
        (await otro.SaveChangesAsync()).Should().BeGreaterThan(0);
    }

    private Task<Result> EjecutarAsync(string comando, CaeManagerDbContext circuito, IAlcanceDatosService alcance)
    {
        var conversaciones = new ConversacionRepository(circuito);
        var propuestas = new PropuestaRecordatorioConversacionRepository(circuito);
        return comando switch
        {
            Descartar => new DescartarRecordatorioConversacionCommandHandler(conversaciones, propuestas, alcance, circuito, null!)
                .Handle(new(_conversacionId, _propuestaId), CancellationToken.None),
            Restaurar => new RestaurarRecordatorioConversacionCommandHandler(conversaciones, propuestas, alcance, circuito, null!)
                .Handle(new(_conversacionId, _propuestaId), CancellationToken.None),
            AsignarElMismoCliente => AsignarClienteAsync(_clienteEmpresarialEnCartera),
            AsignarOtroCliente => AsignarClienteAsync(_otroClienteEmpresarialEnCartera),
            AsignarEjecutivo => new AsignarEjecutivoConversacionCommandHandler(
                    conversaciones, alcance, Doble.De<IDirectorioUsuariosService>(), circuito)
                .Handle(new(_conversacionId, Guid.NewGuid()), CancellationToken.None),
            CambiarEstado => new CambiarEstadoConversacionCommandHandler(conversaciones, alcance, circuito)
                .Handle(new(_conversacionId, EstadoConversacion.Resuelta), CancellationToken.None),
            CambiarPrioridad => new CambiarPrioridadConversacionCommandHandler(
                    conversaciones, alcance, Doble.De<IContextoOperativoConversacionService>(), circuito,
                    NullLogger<CambiarPrioridadConversacionCommandHandler>.Instance)
                .Handle(new(_conversacionId, PrioridadConversacion.Critica), CancellationToken.None),
            VincularOrigen or VincularDestino => new VincularConversacionCommandHandler(
                    conversaciones, new EventoConversacionRepository(circuito), alcance, circuito)
                .Handle(new(_whatsAppId, _conversacionId), CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(comando), comando, null)
        };

        Task<Result> AsignarClienteAsync(Guid clienteEmpresarialId)
        {
            var empresa = Empresa.CrearComoCliente("Cliente de prueba", "B12345674", false, null, null);
            typeof(Entity).GetProperty(nameof(Entity.Id))!.SetValue(empresa, clienteEmpresarialId);
            return new AsignarClienteConversacionCommandHandler(
                    conversaciones, Doble.De<IEmpresaRepository>(empresa), new ContactoWhatsAppRepository(circuito), alcance, circuito)
                .Handle(new(_whatsAppId, clienteEmpresarialId), CancellationToken.None);
        }
    }

    /// <summary>El error de siempre para lo que no se ve, y nada escrito: ni por el Command ni pendiente en el circuito.</summary>
    private async Task DebeSerNoEncontradaAsync(string comando, Result resultado, IReadOnlyList<string> antes)
    {
        resultado.EsFallido.Should().BeTrue();
        (resultado.Error.Codigo, resultado.Error.Mensaje).Should().Be(comando switch
        {
            VincularOrigen => ("Conversacion.NoEncontrada", "No encontramos la conversación de origen."),
            VincularDestino => ("Conversacion.DestinoNoEncontrado", "No encontramos la conversación de destino."),
            _ => ("Conversacion.NoEncontrada", "No encontramos esta conversación.")
        });
        (await FotoAsync()).Should().Equal(antes);
    }

    /// <summary>Todo lo que estos Commands pueden escribir, leído de la base.</summary>
    private async Task<IReadOnlyList<string>> FotoAsync()
    {
        await using var lectura = CrearContexto(_tenant);
        return
        [
            .. (await lectura.Conversaciones.AsNoTracking().OrderBy(c => c.Id).ToListAsync()).Select(c =>
                $"{c.Id} {c.ClienteId} {c.EjecutivoAsignadoId} {c.Estado} {c.Prioridad} {c.Version}"),
            .. (await lectura.Mensajes.AsNoTracking().OrderBy(m => m.Id).ToListAsync()).Select(m => $"{m.Id} {m.ConversacionId}"),
            .. (await lectura.PropuestasRecordatorioConversacion.AsNoTracking().ToListAsync()).Select(p => $"{p.Id} {p.Estado} {p.Version}"),
            .. (await lectura.ContactosWhatsApp.AsNoTracking().ToListAsync()).Select(c => $"{c.Telefono} {c.ClienteId}"),
            .. (await lectura.EventosConversacion.AsNoTracking().OrderBy(e => e.Id).ToListAsync()).Select(e => $"{e.Id} {e.Tipo}")
        ];
    }
}
