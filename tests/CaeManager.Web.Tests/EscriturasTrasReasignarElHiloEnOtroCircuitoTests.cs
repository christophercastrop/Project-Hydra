using CaeManager.Application.Auditoria;
using CaeManager.Application.Centros;
using CaeManager.Application.Clientes;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.AprobarRecordatorioConversacion;
using CaeManager.Application.Comunicaciones.Commands.AsignarClienteConversacion;
using CaeManager.Application.Comunicaciones.Commands.AsignarEjecutivoConversacion;
using CaeManager.Application.Comunicaciones.Commands.CambiarEstadoConversacion;
using CaeManager.Application.Comunicaciones.Commands.CambiarPrioridadConversacion;
using CaeManager.Application.Comunicaciones.Commands.CrearNotaInternaConversacion;
using CaeManager.Application.Comunicaciones.Commands.DescartarRecordatorioConversacion;
using CaeManager.Application.Comunicaciones.Commands.RestaurarRecordatorioConversacion;
using CaeManager.Application.Comunicaciones.Commands.VincularConversacion;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Empresas;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Reclamaciones;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Usuarios;
using CaeManager.Application.Visitas;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using AlcanceMemoizado = CaeManager.Web.Tests.ComandosTrasReasignarElHiloEnOtroCircuitoTests.AlcanceMemoizado;
using Doble = CaeManager.Web.Tests.LecturasTrasUnCambioDeOtroCircuitoTests.Doble;

namespace CaeManager.Web.Tests;

/// <summary>
/// Los Commands que escriben en una conversación, o en su recordatorio, deciden el acceso con lo guardado aunque el
/// circuito la tenga rastreada de antes, y no escriben sobre una copia antigua (issue #757). Se envían por MediatR, con los
/// behaviors reales que descartan la cartera memoizada, traducen el choque de concurrencia y deshacen lo no guardado.
/// </summary>
public class EscriturasTrasReasignarElHiloEnOtroCircuitoTests : HiloReasignadoEnOtroCircuito
{
    private const string Descartar = "Descartar el recordatorio";
    private const string Restaurar = "Restaurar el recordatorio";
    private const string Aprobar = "Aprobar el recordatorio";
    private const string Nota = "Crear una nota interna";
    private const string AsignarElMismoCliente = "Asignar el Cliente empresarial que ya tenía";
    private const string AsignarOtroCliente = "Asignar otro Cliente empresarial";
    private const string AsignarEjecutivo = "Asignar ejecutivo";
    private const string CambiarEstado = "Cambiar el estado";
    private const string CambiarPrioridad = "Cambiar la prioridad";
    private const string VincularOrigen = "Vincular, cambia el origen";
    private const string VincularDestino = "Vincular, cambia el destino";
    private const string CorregirElContacto = "Asignar el Cliente empresarial que ya tenía, con el teléfono apuntado a otro";
    private const string VincularCerradaOrigen = "Vincular mensajes antiguos de un origen Cerrado, cambia el origen";
    private const string VincularCerradaDestino = "Vincular mensajes antiguos de un origen Cerrado, cambia el destino";
    private const string Telefono = "+34600000000";

    /// <summary>Lo que registra <c>AddApplication</c>, con solo los behaviors que se prueban: los demás piden servicios de otros módulos.</summary>
    private static readonly Lazy<ServiceDescriptor[]> Aplicacion = new(() =>
    {
        Type[] behaviors = [typeof(InvalidacionAlcanceBehavior<,>), typeof(RestauracionCambiosDeComandoBehavior<,>), typeof(ConcurrenciaBehavior<,>)];
        var servicios = new ServiceCollection();
        servicios.AddLogging();
        servicios.AddApplication();
        return [.. servicios.Where(d => d.ServiceType.Name != typeof(IPipelineBehavior<,>).Name || behaviors.Contains(d.ImplementationType))];
    });

    private readonly Guid _otroClienteEmpresarialEnCartera = Guid.NewGuid();
    private Guid _whatsAppId;
    private Guid _propuestaId;

    /// <summary>Los que parten de la copia cargada; los del recordatorio y la nota releen la conversación y no chocan con una copia antigua.</summary>
    private static readonly string[] SobreLaConversacion =
        [AsignarElMismoCliente, CorregirElContacto, AsignarOtroCliente, AsignarEjecutivo, CambiarEstado, CambiarPrioridad,
            VincularOrigen, VincularDestino, VincularCerradaOrigen, VincularCerradaDestino];

    public static TheoryData<string> ModificanLaConversacion => new(SobreLaConversacion);

    public static TheoryData<string> Todos => new([Descartar, Restaurar, Aprobar, Nota, .. SobreLaConversacion]);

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

        await DebeSerNoEncontradaAsync(comando, circuito, resultado, antes);
    }

    /// <summary>La conversación no cambia: cambia la cartera, que el circuito tiene memoizada hasta que empieza el Command.</summary>
    [Theory]
    [InlineData(Descartar)]
    [InlineData(Restaurar)]
    [InlineData(Aprobar)]
    [InlineData(Nota)]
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
        var antes = await FotoAsync();

        var resultado = await EjecutarAsync(comando, circuito, alcance);

        await DebeSerNoEncontradaAsync(comando, circuito, resultado, antes);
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

        await DebeSerConflictoAsync(circuito, resultado, antes);

        if (comando == AsignarEjecutivo)
        {
            // El reintento desde la misma pantalla aún cree que nadie la atiende; con la pantalla releída, guarda.
            (await EjecutarAsync(comando, circuito, CarteraDeDos)).Error.Codigo.Should().Be(AsignarEjecutivoConversacionCommandHandler.CodigoYaReasignada);
            (await FotoAsync()).Should().Equal(antes);
            var elegida = Guid.NewGuid();
            (await EnviarAsync(new AsignarEjecutivoConversacionCommand(_conversacionId, elegida, ejecutivo), circuito, CarteraDeDos))
                .EsExitoso.Should().BeTrue();
            await using var guardada = CrearContexto(_tenant);
            (await guardada.Conversaciones.SingleAsync(c => c.Id == _conversacionId)).EjecutivoAsignadoId.Should().Be(elegida);
        }
        else
        {
            (await EjecutarAsync(comando, circuito, CarteraDeDos)).EsExitoso.Should().BeTrue();
            await using var comprobacion = CrearContexto(_tenant);
            (await comprobacion.Conversaciones.SingleAsync(c => c.Id == ConversacionQueCambia(comando)))
                .EjecutivoAsignadoId.Should().Be(ejecutivo, "el reintento no pisa lo que guardó la otra persona");
        }
    }

    /// <summary>
    /// La carrera entre comprobar y guardar: la frena el token Version, también cuando lo que el Command escribe está en
    /// otra tabla y la fila de la conversación no cambiaría.
    /// </summary>
    [Theory]
    [MemberData(nameof(Todos))]
    public async Task Reasignada_entre_la_comprobacion_y_el_guardado_el_token_Version_impide_escribir(string comando)
    {
        await using var circuito = await AbrirAsync(comando);
        IReadOnlyList<string>? antes = null;
        circuito.SavingChanges += (_, _) =>
        {
            if (antes is not null)
                return;
            CambiarDesdeOtroCircuitoAsync(comando, c => c.AsignarCliente(Guid.NewGuid())).GetAwaiter().GetResult();
            antes = FotoAsync().GetAwaiter().GetResult();
        };

        var resultado = await EjecutarAsync(comando, circuito, CarteraDeDos);

        antes.Should().NotBeNull("control: el cambio ajeno ocurre después de cargar y antes de guardar");
        await DebeSerConflictoAsync(circuito, resultado, antes!);
    }

    /// <summary>
    /// El origen ya estaba Cerrado, así que la primera vinculación solo le quita los mensajes y le renueva la versión. Quien lo
    /// tenía cargado con ellos no puede llevárselos después a otro hilo: choca y, al repetir, se le dice que ya se vinculó.
    /// </summary>
    [Fact]
    public async Task Un_origen_Cerrado_que_otro_circuito_ya_vinculo_no_se_vincula_con_la_copia_antigua()
    {
        await using var primero = await AbrirAsync(VincularCerradaOrigen);
        var otroDestino = new Conversacion("Otro hilo", _clienteEmpresarialEnCartera);
        await using (var siembra = CrearContexto(_tenant))
        {
            siembra.Add(otroDestino);
            await siembra.SaveChangesAsync();
        }

        await using var segundo = CrearContexto(_tenant);
        (await segundo.Conversaciones.Include(c => c.Mensajes).SingleAsync(c => c.Id == _whatsAppId)).Mensajes.Should().ContainSingle();

        (await EjecutarAsync(VincularCerradaOrigen, primero, CarteraDeDos)).EsExitoso.Should().BeTrue();
        await using (var comprobacion = CrearContexto(_tenant))
            (await comprobacion.Mensajes.CountAsync(m => m.ConversacionId == _conversacionId)).Should().Be(2, "el suyo y el del origen");
        var antes = await FotoAsync();

        await DebeSerConflictoAsync(
            segundo, await EnviarAsync(new VincularConversacionCommand(_whatsAppId, otroDestino.Id), segundo, CarteraDeDos), antes);

        var repetido = await EnviarAsync(new VincularConversacionCommand(_whatsAppId, otroDestino.Id), segundo, CarteraDeDos);

        repetido.EsFallido.Should().BeTrue();
        repetido.Error.Codigo.Should().Be("Conversacion.OrigenYaVinculado");
        await DebeQuedarSinEscribirAsync(segundo, antes);
    }

    /// <summary>
    /// Igual, pero el otro circuito termina cuando este ya había leído el origen con sus mensajes: lo frena la versión al
    /// bloquear la fila.
    /// </summary>
    [Fact]
    public async Task Un_origen_Cerrado_que_otro_circuito_vincula_tras_leerlo_no_se_lleva_los_mensajes_a_otro_hilo()
    {
        await using var circuito = await AbrirAsync(VincularCerradaOrigen);
        var otroDestino = new Conversacion("Otro hilo", _clienteEmpresarialEnCartera);
        await using (var siembra = CrearContexto(_tenant))
        {
            siembra.Add(otroDestino);
            await siembra.SaveChangesAsync();
        }

        IReadOnlyList<string>? antes = null;
        circuito.SavingChanges += (_, _) =>
        {
            if (antes is not null)
                return;
            using var otro = CrearContexto(_tenant);
            EnviarAsync(new VincularConversacionCommand(_whatsAppId, otroDestino.Id), otro, CarteraDeDos).GetAwaiter().GetResult()
                .EsExitoso.Should().BeTrue();
            antes = FotoAsync().GetAwaiter().GetResult();
        };

        var resultado = await EjecutarAsync(VincularCerradaOrigen, circuito, CarteraDeDos);

        antes.Should().NotBeNull("control: el otro circuito vincula después de que este lea el origen");
        await DebeSerConflictoAsync(circuito, resultado, antes!);
        (await EjecutarAsync(VincularCerradaOrigen, circuito, CarteraDeDos)).Error.Codigo.Should().Be("Conversacion.OrigenYaVinculado");
        await DebeQuedarSinEscribirAsync(circuito, antes!);
        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.Mensajes.CountAsync(m => m.ConversacionId == otroDestino.Id)).Should().Be(1);
        (await comprobacion.EventosConversacion.CountAsync(e => e.Tipo == TipoEventoConversacion.ConversacionVinculada)).Should().Be(1);
    }

    [Fact]
    public async Task Repetir_el_Cliente_empresarial_que_la_conversacion_y_el_telefono_ya_tienen_no_escribe()
    {
        await using var circuito = await AbrirAsync(AsignarElMismoCliente);
        (await EjecutarAsync(AsignarElMismoCliente, circuito, CarteraDeDos)).EsExitoso.Should().BeTrue();
        var antes = await FotoAsync();

        (await EjecutarAsync(AsignarElMismoCliente, circuito, CarteraDeDos)).EsExitoso.Should().BeTrue();

        (await FotoAsync()).Should().Equal(antes, "ni siquiera se renueva la versión");
    }

    /// <summary>El conflicto suelta la conversación, pero el contacto cargado seguía diciendo lo que ya no está guardado.</summary>
    [Fact]
    public async Task Tras_el_conflicto_el_reintento_deja_el_telefono_en_el_mismo_Cliente_empresarial_que_el_hilo()
    {
        await using var circuito = await AbrirAsync(AsignarElMismoCliente);
        (await EjecutarAsync(AsignarElMismoCliente, circuito, CarteraDeDos)).EsExitoso.Should().BeTrue();
        await using (var otro = CrearContexto(_tenant))
        {
            (await otro.Conversaciones.SingleAsync(c => c.Id == _whatsAppId)).AsignarCliente(_otroClienteEmpresarialEnCartera);
            (await otro.ContactosWhatsApp.SingleAsync()).ReasignarCliente(_otroClienteEmpresarialEnCartera);
            await otro.SaveChangesAsync();
        }

        var antes = await FotoAsync();
        await DebeSerConflictoAsync(circuito, await EjecutarAsync(AsignarElMismoCliente, circuito, CarteraDeDos), antes);

        (await EjecutarAsync(AsignarElMismoCliente, circuito, CarteraDeDos)).EsExitoso.Should().BeTrue();

        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.Conversaciones.SingleAsync(c => c.Id == _whatsAppId)).ClienteId.Should().Be(_clienteEmpresarialEnCartera);
        (await comprobacion.ContactosWhatsApp.SingleAsync()).ClienteId.Should().Be(_clienteEmpresarialEnCartera);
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

    /// <summary>La versión no delata lo pendiente, porque solo cambia al guardar: hay que preguntar por ello.</summary>
    [Theory]
    [MemberData(nameof(Todos))]
    public async Task Con_cambios_del_circuito_sin_guardar_no_los_guarda_ni_los_pierde(string comando)
    {
        await using var circuito = await AbrirAsync(comando);
        var id = ConversacionQueCambia(comando);
        var cargada = circuito.Conversaciones.Local.Single(c => c.Id == id);
        var ejecutivo = Guid.NewGuid();
        cargada.Asignar(ejecutivo);
        var antes = await FotoAsync();

        var resultado = await EjecutarAsync(comando, circuito, CarteraDeDos);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.CambiosSinGuardar");
        (await FotoAsync()).Should().Equal(antes);
        cargada.EjecutivoAsignadoId.Should().Be(ejecutivo);
        circuito.Entry(cargada).State.Should().Be(EntityState.Modified);
    }

    /// <summary>El recordatorio y la nota se deciden con la conversación releída: que el circuito la tuviera de antes no es un conflicto.</summary>
    [Theory]
    [InlineData(Descartar, EstadoPropuestaRecordatorio.Descartada)]
    [InlineData(Restaurar, EstadoPropuestaRecordatorio.Pendiente)]
    [InlineData(Aprobar, EstadoPropuestaRecordatorio.Aprobada)]
    [InlineData(Nota, EstadoPropuestaRecordatorio.Pendiente)]
    public async Task Lo_que_no_modifica_la_conversacion_se_guarda_aunque_la_cargada_sea_antigua(string comando, EstadoPropuestaRecordatorio esperado)
    {
        await using var circuito = await AbrirAsync(comando);
        await CambiarDesdeOtroCircuitoAsync(comando, c => c.Asignar(Guid.NewGuid()));

        (await EjecutarAsync(comando, circuito, CarteraDeDos)).EsExitoso.Should().BeTrue();

        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.PropuestasRecordatorioConversacion.SingleAsync()).Estado.Should().Be(esperado);
    }

    /// <summary>La copia del circuito no cuenta, pero la versión con la que se leyó la propuesta sí: de ella sale el destinatario mostrado.</summary>
    [Fact]
    public async Task Aprobar_con_la_version_anterior_a_un_cambio_guardado_no_escribe_nada()
    {
        await using var circuito = await AbrirAsync(Aprobar);
        var vista = VersionGuardada();
        await CambiarDesdeOtroCircuitoAsync(Aprobar, c => c.Asignar(Guid.NewGuid()));
        var antes = await FotoAsync();

        var resultado = await EnviarAsync(
            new AprobarRecordatorioConversacionCommand(_conversacionId, _propuestaId, "¿Has podido reunir la documentación?", vista), circuito, CarteraDeDos);

        resultado.Error.Codigo.Should().Be("Conversacion.CambioAntesDeEnviar");
        (await FotoAsync()).Should().Equal(antes);
    }

    /// <summary>
    /// La carrera entre comprobar y guardar, cuando la espera ya ha terminado: el motivo es ese y no un conflicto, y la propuesta
    /// no se descarta aquí. En el primer guardado se aprueba o, si la espera terminó antes, se descarta; en el segundo, el
    /// remitente simulado registra el mensaje, y solo después se libera la reserva.
    /// </summary>
    [Theory]
    [InlineData(false, 1, 1)]
    [InlineData(true, 1, 1)]
    [InlineData(false, 2, 3)]
    public async Task Si_la_espera_termina_al_guardar_el_recordatorio_ya_no_aplica_y_sigue_pendiente(
        bool terminoAntes, int guardado, int guardadosEsperados)
    {
        await using var circuito = await AbrirAsync(Aprobar);
        if (terminoAntes)
            await CambiarDesdeOtroCircuitoAsync(Aprobar, TerminaLaEspera);
        var guardados = 0;
        circuito.SavingChanges += (_, _) =>
        {
            if (++guardados == guardado)
                CambiarDesdeOtroCircuitoAsync(Aprobar, terminoAntes ? c => c.Asignar(Guid.NewGuid()) : TerminaLaEspera).GetAwaiter().GetResult();
        };

        var resultado = await EjecutarAsync(Aprobar, circuito, CarteraDeDos);

        guardados.Should().Be(guardadosEsperados, "tras el choque no se escribe ningún descarte");
        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Recordatorio.YaNoAplica");
        (await circuito.SaveChangesAsync()).Should().Be(0, "no queda nada pendiente en el circuito");
        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.PropuestasRecordatorioConversacion.SingleAsync()).Estado.Should().Be(EstadoPropuestaRecordatorio.Pendiente);
        (await comprobacion.Mensajes.AnyAsync(m => m.ConversacionId == _conversacionId && m.Direccion == DireccionMensaje.Saliente))
            .Should().BeFalse();
    }

    private static void TerminaLaEspera(Conversacion conversacion) =>
        conversacion.CambiarEstado(EstadoConversacion.Abierta).EsExitoso.Should().BeTrue();

    /// <summary>La espera terminó, pero la conversación sale de la cartera justo al guardar: no se dice que terminó ni se escribe.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reasignada_al_guardar_con_la_espera_terminada_sigue_el_conflicto_y_no_se_escribe(bool terminoAntes)
    {
        await using var circuito = await AbrirAsync(Aprobar);
        if (terminoAntes)
            await CambiarDesdeOtroCircuitoAsync(Aprobar, TerminaLaEspera);
        IReadOnlyList<string>? antes = null;
        circuito.SavingChanges += (_, _) =>
        {
            if (antes is not null)
                return;
            CambiarDesdeOtroCircuitoAsync(Aprobar, c =>
            {
                if (!terminoAntes)
                    TerminaLaEspera(c);
                c.AsignarCliente(Guid.NewGuid());
            }).GetAwaiter().GetResult();
            antes = FotoAsync().GetAwaiter().GetResult();
        };

        var resultado = await EjecutarAsync(Aprobar, circuito, CarteraDeDos);

        antes.Should().NotBeNull("control: la reasignación entra entre comprobar y guardar");
        await DebeSerConflictoAsync(circuito, resultado, antes!);
    }
    [Fact]
    public async Task Si_otra_persona_descarta_a_la_vez_la_propuesta_de_una_espera_terminada_el_motivo_es_el_mismo()
    {
        await using var circuito = await AbrirAsync(Aprobar);
        await CambiarDesdeOtroCircuitoAsync(Aprobar, TerminaLaEspera);
        IReadOnlyList<string>? antes = null;
        circuito.SavingChanges += (_, _) =>
        {
            if (antes is not null)
                return;
            using (var otro = CrearContexto(_tenant))
            {
                otro.PropuestasRecordatorioConversacion.Single().Descartar(DateTime.UtcNow).EsExitoso.Should().BeTrue();
                otro.SaveChanges();
            }

            antes = FotoAsync().GetAwaiter().GetResult();
        };

        var resultado = await EjecutarAsync(Aprobar, circuito, CarteraDeDos);

        antes.Should().NotBeNull("control: el otro descarte entra antes de guardar este");
        resultado.Error.Codigo.Should().Be("Recordatorio.YaNoAplica");
        await DebeQuedarSinEscribirAsync(circuito, antes!);
    }

    /// <summary>Su envío está en curso: descartarla, o devolverla a Pendiente, permitiría un segundo correo.</summary>
    [Fact]
    public async Task Si_otra_persona_la_aprobo_antes_el_conflicto_no_toca_su_propuesta_aunque_la_espera_haya_terminado()
    {
        await using var circuito = await AbrirAsync(Aprobar);
        IReadOnlyList<string>? antes = null;
        circuito.SavingChanges += (_, _) =>
        {
            if (antes is not null)
                return;
            using (var otro = CrearContexto(_tenant))
            {
                otro.PropuestasRecordatorioConversacion.Single().Aprobar(DateTime.UtcNow).EsExitoso.Should().BeTrue();
                otro.Conversaciones.Single(c => c.Id == _conversacionId).CambiarEstado(EstadoConversacion.Abierta).EsExitoso.Should().BeTrue();
                otro.SaveChanges();
            }

            antes = FotoAsync().GetAwaiter().GetResult();
        };

        var resultado = await EjecutarAsync(Aprobar, circuito, CarteraDeDos);

        antes.Should().NotBeNull("control: la otra persona aprueba después de cargar y antes de guardar");
        await DebeSerConflictoAsync(circuito, resultado, antes!);
    }

    /// <summary>Otra persona descartó la propuesta y la restauró: sigue Pendiente, y la cargada en el circuito es de otra versión.</summary>
    [Theory]
    [InlineData(Descartar, EstadoPropuestaRecordatorio.Descartada)]
    [InlineData(Aprobar, EstadoPropuestaRecordatorio.Aprobada)]
    public async Task El_recordatorio_se_decide_con_la_propuesta_guardada_y_no_con_la_cargada(string comando, EstadoPropuestaRecordatorio esperado)
    {
        await using var circuito = await AbrirAsync(comando);
        foreach (var deOtro in new[] { Descartar, Restaurar })
        {
            await using var otro = CrearContexto(_tenant);
            (await EjecutarAsync(deOtro, otro, CarteraDeDos)).EsExitoso.Should().BeTrue();
        }

        (await EjecutarAsync(comando, circuito, CarteraDeDos)).EsExitoso.Should().BeTrue();

        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.PropuestasRecordatorioConversacion.SingleAsync()).Estado.Should().Be(esperado);
    }

    /// <summary>
    /// Otra persona responde: el proveedor ya aceptó el mensaje y falta registrarlo. Un Command que entre medias no cambia la
    /// fila de la conversación, porque escribe en otra tabla, no puede hacer que ese registro choque. Vincular no está aquí:
    /// se lleva los mensajes, renueva las dos versiones y el registro se repite.
    /// </summary>
    [Theory]
    [InlineData(Descartar)]
    [InlineData(Restaurar)]
    [InlineData(Nota)]
    [InlineData(AsignarElMismoCliente)]
    [InlineData(CorregirElContacto)]
    public async Task Un_Command_que_no_cambia_la_conversacion_no_impide_registrar_una_respuesta_que_ya_salio(string comando)
    {
        await using var circuito = await AbrirAsync(comando);
        var id = ConversacionQueCambia(comando);
        await using var respuesta = CrearContexto(_tenant);
        var hilo = await respuesta.Conversaciones.Include(c => c.Mensajes).SingleAsync(c => c.Id == id);

        (await EjecutarAsync(comando, circuito, CarteraDeDos)).EsExitoso.Should().BeTrue();

        hilo.AgregarMensaje(DireccionMensaje.Saliente, hilo.Canal, "respuesta@ejemplo.es", "Recibido", DateTime.UtcNow.AddHours(1));
        respuesta.ChangeTracker.Entries<Conversacion>().Single(e => e.Entity.Id == id).State
            .Should().Be(EntityState.Modified, "control: registrar la respuesta compara la versión de la conversación");
        await respuesta.SaveChangesAsync();

        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.Mensajes.CountAsync(m => m.ConversacionId == id && m.Direccion == DireccionMensaje.Saliente)).Should().Be(1);
    }

    /// <summary>Comparar la versión marca la fila de la conversación, pero no la cambia: la auditoría no dice que alguien la modificó.</summary>
    [Theory]
    [InlineData(Descartar)]
    [InlineData(Nota)]
    [InlineData(CorregirElContacto)]
    public async Task Comparar_la_version_no_deja_una_modificacion_de_la_conversacion_en_la_auditoria(string comando)
    {
        await using var circuito = await AbrirAsync(comando, new AuditoriaInterceptor(Doble.De<IActorAuditoria>(ActorAuditoria.SinResolver)));

        (await EjecutarAsync(comando, circuito, CarteraDeDos)).EsExitoso.Should().BeTrue();

        await using var comprobacion = CrearContexto(_tenant);
        var auditadas = await comprobacion.RegistrosAuditoria.IgnoreQueryFilters().Select(r => r.EntidadTipo).ToListAsync();
        auditadas.Should().NotBeEmpty("control: lo que sí cambió se audita").And.NotContain(nameof(Conversacion));
    }

    /// <summary>Si la conversación cambia de verdad en el mismo guardado que pide compararla, su versión se renueva y el cambio se audita.</summary>
    [Fact]
    public async Task Un_cambio_real_junto_a_la_comparacion_renueva_la_version_y_queda_auditado()
    {
        await using var circuito = await AbrirAsync(
            AsignarOtroCliente, new AuditoriaInterceptor(Doble.De<IActorAuditoria>(ActorAuditoria.SinResolver)));
        var conversacion = circuito.Conversaciones.Local.Single(c => c.Id == _conversacionId);
        var version = conversacion.Version;

        new ConversacionRepository(circuito).ExigirMismaVersionAlGuardar(conversacion);
        conversacion.AsignarCliente(_otroClienteEmpresarialEnCartera);
        await circuito.SaveChangesAsync();

        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.Conversaciones.SingleAsync(c => c.Id == _conversacionId)).Version.Should().NotBe(version);
        var fila = await comprobacion.RegistrosAuditoria.IgnoreQueryFilters().SingleAsync(r => r.EntidadTipo == nameof(Conversacion));
        fila.Accion.Should().Be("Modificado");
        fila.DatosDespues.Should().Contain(nameof(Conversacion.ClienteId)).And.Contain(_otroClienteEmpresarialEnCartera.ToString());
    }

    /// <summary>
    /// La prioridad ya está guardada y falla el guardado que confirma el aviso. Lo que quedó sin guardar no puede bloquear
    /// los demás Commands del circuito.
    /// </summary>
    [Fact]
    public async Task Si_falla_confirmar_el_aviso_de_prioridad_Critica_el_circuito_sigue_pudiendo_escribir()
    {
        var fallo = new FallaUnaVez(() => new InvalidOperationException("Fallo de la prueba"), intento: 2);
        await using var circuito = await AbrirAsync(CambiarPrioridad, fallo);

        (await EnviarAsync(new CambiarPrioridadConversacionCommand(_conversacionId, PrioridadConversacion.Critica), circuito, CarteraDeDos,
            new AvisoQueLlega(circuito))).EsExitoso.Should().BeTrue();
        fallo.Intentos.Should().Be(2, "control: el primer guardado escribe la prioridad y el segundo, el que confirma el aviso, falla");

        (await EjecutarAsync(AsignarEjecutivo, circuito, CarteraDeDos)).EsExitoso.Should().BeTrue();

        await using var comprobacion = CrearContexto(_tenant);
        var guardada = await comprobacion.Conversaciones.SingleAsync(c => c.Id == _conversacionId);
        guardada.Prioridad.Should().Be(PrioridadConversacion.Critica);
        guardada.AvisoCriticaPendienteId.Should().NotBeNull("el proceso de fondo lo reintenta");
        guardada.EjecutivoAsignadoId.Should().NotBeNull();
    }
    /// <summary>
    /// Comparar sin renovar vale para un guardado y hay que pedirlo. Marcar <c>Version</c> como modificada, sin más, la renueva:
    /// de eso depende que choquen dos decisiones sobre la misma Asignación de Cartera.
    /// </summary>
    [Fact]
    public async Task Marcar_la_Version_sin_pedir_solo_la_comparacion_la_renueva()
    {
        await using var circuito = await CircuitoConElHiloAbiertoAsync();
        var hilo = circuito.Conversaciones.Local.Single(c => c.Id == _conversacionId);
        var inicial = hilo.Version;

        new ConversacionRepository(circuito).ExigirMismaVersionAlGuardar(hilo);
        (await circuito.SaveChangesAsync()).Should().Be(1, "control: compara la versión con un UPDATE");
        hilo.Version.Should().Be(inicial);

        circuito.Entry(hilo).Property(c => c.Version).IsModified = true;
        await circuito.SaveChangesAsync();

        hilo.Version.Should().NotBe(inicial);
    }

    /// <summary>El guardado del Command se llevaría por delante lo pendiente en cualquier otra conversación del circuito, o lo perdería.</summary>
    [Theory]
    [MemberData(nameof(Todos))]
    public async Task Con_cambios_sin_guardar_en_otra_conversacion_no_los_guarda_ni_los_pierde(string comando)
    {
        await using var circuito = await AbrirAsync(comando);
        var ajena = new Conversacion("Otro hilo", _clienteEmpresarialEnCartera);
        await using (var siembra = CrearContexto(_tenant))
        {
            siembra.Add(ajena);
            await siembra.SaveChangesAsync();
        }

        var cargada = await circuito.Conversaciones.SingleAsync(c => c.Id == ajena.Id);
        var ejecutivo = Guid.NewGuid();
        cargada.Asignar(ejecutivo);
        var antes = await FotoAsync();

        var resultado = await EjecutarAsync(comando, circuito, CarteraDeDos);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.CambiosSinGuardar");
        (await FotoAsync()).Should().Equal(antes);
        cargada.EjecutivoAsignadoId.Should().Be(ejecutivo);
        circuito.Entry(cargada).State.Should().Be(EntityState.Modified);
    }

    /// <summary>
    /// El origen recibió antes mensajes antiguos de otra conversación. El circuito que lo tenía cargado sin ellos decidió
    /// vincularlo sin haberlos visto: choca sin escribir nada y, al repetir, los traslada todos.
    /// </summary>
    [Fact]
    public async Task Vincular_un_origen_que_recibio_mensajes_antiguos_en_otro_circuito_choca_y_al_repetir_los_traslada_todos()
    {
        await using var circuito = await AbrirAsync(VincularOrigen);
        var antigua = Conversacion.CrearWhatsApp(Telefono, Guid.NewGuid(), _clienteEmpresarialEnCartera, null);
        antigua.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.WhatsApp, Telefono, "Antes", DateTime.UtcNow.AddDays(-40));
        antigua.CambiarEstado(EstadoConversacion.Cerrada).EsExitoso.Should().BeTrue();
        await using (var siembra = CrearContexto(_tenant))
        {
            siembra.Add(antigua);
            await siembra.SaveChangesAsync();
        }

        foreach (var id in new[] { _whatsAppId, antigua.Id })
            (await circuito.Conversaciones.Include(c => c.Mensajes).SingleAsync(c => c.Id == id)).Mensajes.Should().ContainSingle();
        await using (var otro = CrearContexto(_tenant))
            (await EnviarAsync(new VincularConversacionCommand(antigua.Id, _whatsAppId), otro, CarteraDeDos)).EsExitoso.Should().BeTrue();

        var antes = await FotoAsync();
        await DebeSerConflictoAsync(circuito, await EjecutarAsync(VincularOrigen, circuito, CarteraDeDos), antes);

        (await EjecutarAsync(VincularOrigen, circuito, CarteraDeDos)).EsExitoso.Should().BeTrue();

        await using var comprobacion = CrearContexto(_tenant);
        (await comprobacion.Mensajes.CountAsync(m => m.ConversacionId == _whatsAppId)).Should().Be(0);
        (await comprobacion.Mensajes.CountAsync(m => m.ConversacionId == _conversacionId)).Should().Be(3);
    }

    /// <summary>También visible para quien vincula, pero de otro Cliente empresarial: el error no dice que existe.</summary>
    [Fact]
    public async Task Un_destino_de_otro_Cliente_empresarial_responde_no_encontrado_aunque_la_copia_cargada_sea_antigua()
    {
        await using var circuito = await AbrirAsync(VincularDestino);
        await CambiarDesdeOtroCircuitoAsync(VincularDestino, c => c.AsignarCliente(_otroClienteEmpresarialEnCartera));
        var antes = await FotoAsync();

        var resultado = await EjecutarAsync(VincularDestino, circuito, CarteraDeDos);

        await DebeSerNoEncontradaAsync(VincularDestino, circuito, resultado, antes);
    }

    /// <summary>El guardado que se repite por una acreditación ya existente es el mismo guardado: sigue sin renovar la versión.</summary>
    [Fact]
    public async Task Comparar_la_version_sin_renovarla_vale_tambien_para_el_reintento_del_mismo_guardado()
    {
        var fallo = new FallaUnaVez(() => new DbUpdateException("Fallo al guardar", new PostgresException(
            "duplicate key value violates unique constraint", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation,
            constraintName: CaeManagerDbContext.IndiceUnicoParAcreditacion)));
        await using var circuito = CrearContexto(new TenantActualAmbiental { TenantId = _tenant }, [], [fallo]);
        var hilo = await circuito.Conversaciones.SingleAsync(c => c.Id == _conversacionId);
        var inicial = hilo.Version;
        var (documento, acceso) = (Guid.NewGuid(), Guid.NewGuid());
        circuito.AddRange(new AcreditacionDocumentoPlataforma(documento, acceso), new AcreditacionDocumentoPlataforma(documento, acceso));

        new ConversacionRepository(circuito).ExigirMismaVersionAlGuardar(hilo);
        (await circuito.SaveChangesAsync()).Should().Be(2, "control: la conversación y la acreditación que no se repite");

        fallo.Intentos.Should().Be(2, "control: el primer intento falló y el guardado se repitió");
        hilo.Version.Should().Be(inicial);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_peticion_de_solo_comparar_no_sobrevive_a_un_guardado_que_falla_antes_de_leerla(bool asincrono)
    {
        var fallo = new FallaUnaVez(() => new InvalidOperationException("Fallo de la prueba"));
        await using var circuito = CrearContexto(new TenantActualAmbiental { TenantId = _tenant }, [fallo], []);
        var hilo = await circuito.Conversaciones.SingleAsync(c => c.Id == _conversacionId);
        var inicial = hilo.Version;
        new ConversacionRepository(circuito).ExigirMismaVersionAlGuardar(hilo);

        var guardar = async () => { _ = asincrono ? await circuito.SaveChangesAsync() : circuito.SaveChanges(); };
        await guardar.Should().ThrowAsync<InvalidOperationException>();
        circuito.VersionesQueSoloSeComparan.Should().BeEmpty();

        circuito.Entry(hilo).Property(c => c.Version).IsModified = true;
        await circuito.SaveChangesAsync();
        hilo.Version.Should().NotBe(inicial, "nadie ha pedido solo comparar en este guardado");
    }

    /// <summary>Confirma el evento en la conversación del circuito, como el servicio real; sin él, el fallo no tendría dónde ocurrir.</summary>
    private sealed class AvisoQueLlega(CaeManagerDbContext circuito) : IContextoOperativoConversacionService
    {
        public Task<OperacionDeConversacion?> ResolverAsync(
            Guid propietarioTenantId, Guid? clienteEmpresarialId, Guid? empresaId, CancellationToken cancellationToken) =>
            Task.FromResult<OperacionDeConversacion?>(new(Guid.NewGuid(), Guid.NewGuid()));

        public async Task AvisarCriticaAsync(OperacionDeConversacion operacion, Guid eventoId, CancellationToken cancellationToken)
        {
            circuito.Conversaciones.Local.Single(c => c.AvisoCriticaPendienteId == eventoId).ConfirmarAvisoCritica(eventoId);
            await circuito.SaveChangesAsync(cancellationToken);
        }
    }

    private sealed class FallaUnaVez(Func<Exception> error, int intento = 1) : SaveChangesInterceptor
    {
        public int Intentos { get; private set; }

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) =>
            ++Intentos == intento ? throw error() : result;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(SavingChanges(eventData, result));
    }

    private IAlcanceDatosService CarteraDeDos =>
        Doble.De<IAlcanceDatosService>((IReadOnlyList<Guid>)new[] { _clienteEmpresarialEnCartera, _otroClienteEmpresarialEnCartera });

    /// <summary>
    /// El hilo de correo espera respuesta y tiene un recordatorio propuesto; el de WhatsApp es del mismo Cliente empresarial
    /// y su mensaje es más reciente. En los casos en que vincular no cambia ninguna fila, el de WhatsApp ya está Cerrado y su
    /// mensaje es anterior a la espera del de correo. El circuito devuelto los tiene cargados todos.
    /// </summary>
    private async Task<CaeManagerDbContext> AbrirAsync(string comando, params IInterceptor[] delante)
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

            var soloMensajesAntiguos = comando is VincularCerradaOrigen or VincularCerradaDestino;
            var whatsApp = Conversacion.CrearWhatsApp(Telefono, Guid.NewGuid(), _clienteEmpresarialEnCartera, null);
            whatsApp.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.WhatsApp, Telefono, "Hola",
                soloMensajesAntiguos ? ahora.AddDays(-30) : ahora.AddMinutes(5));
            if (soloMensajesAntiguos)
                whatsApp.CambiarEstado(EstadoConversacion.Cerrada).EsExitoso.Should().BeTrue();
            _whatsAppId = whatsApp.Id;
            if (comando == CorregirElContacto)
                siembra.Add(new ContactoWhatsApp(Telefono, _otroClienteEmpresarialEnCartera));

            siembra.AddRange(propuesta, whatsApp);
            await siembra.SaveChangesAsync();
        }

        var circuito = CrearContexto(new TenantActualAmbiental { TenantId = _tenant }, delante, []);
        (await circuito.Conversaciones.ToListAsync()).Should().HaveCount(2);
        await circuito.PropuestasRecordatorioConversacion.SingleAsync();
        return circuito;
    }

    /// <summary>La conversación del Command que otra persona cambia desde otro circuito.</summary>
    private Guid ConversacionQueCambia(string comando) =>
        comando is AsignarElMismoCliente or CorregirElContacto or AsignarOtroCliente or VincularOrigen or VincularCerradaOrigen
            ? _whatsAppId : _conversacionId;

    private async Task CambiarDesdeOtroCircuitoAsync(string comando, Action<Conversacion> cambio)
    {
        var id = ConversacionQueCambia(comando);
        await using var otro = CrearContexto(_tenant);
        cambio(await otro.Conversaciones.SingleAsync(c => c.Id == id));
        (await otro.SaveChangesAsync()).Should().BeGreaterThan(0);
    }

    /// <summary>La versión que enseñaba el circuito: la de su copia. Lo que una pantalla atrasada envía está en <see cref="AsignarClienteConVersionVistaTests"/>.</summary>
    private Guid VersionVista(CaeManagerDbContext circuito) => circuito.Conversaciones.Local.Single(c => c.Id == _whatsAppId).Version;

    /// <summary>La versión de una propuesta recién leída, que no sale de la copia del circuito sino de lo guardado.</summary>
    private Guid VersionGuardada()
    {
        using var lectura = CrearContexto(_tenant);
        return lectura.Conversaciones.Where(c => c.Id == _conversacionId).Select(c => c.Version).SingleOrDefault();
    }

    private Task<Result> EjecutarAsync(string comando, CaeManagerDbContext circuito, IAlcanceDatosService alcance) =>
        EnviarAsync(comando switch
        {
            Descartar => new DescartarRecordatorioConversacionCommand(_conversacionId, _propuestaId),
            Restaurar => new RestaurarRecordatorioConversacionCommand(_conversacionId, _propuestaId),
            Aprobar => new AprobarRecordatorioConversacionCommand(_conversacionId, _propuestaId, "¿Has podido reunir la documentación pendiente?", VersionGuardada()),
            Nota => new CrearNotaInternaConversacionCommand(_conversacionId, "Llamar antes de las diez."),
            AsignarElMismoCliente or CorregirElContacto => new AsignarClienteConversacionCommand(_whatsAppId, _clienteEmpresarialEnCartera, VersionVista(circuito)),
            AsignarOtroCliente => new AsignarClienteConversacionCommand(_whatsAppId, _otroClienteEmpresarialEnCartera, VersionVista(circuito)),
            AsignarEjecutivo => new AsignarEjecutivoConversacionCommand(_conversacionId, Guid.NewGuid(), null),
            CambiarEstado => new CambiarEstadoConversacionCommand(_conversacionId, EstadoConversacion.Resuelta),
            CambiarPrioridad => new CambiarPrioridadConversacionCommand(_conversacionId, PrioridadConversacion.Critica),
            VincularOrigen or VincularDestino or VincularCerradaOrigen or VincularCerradaDestino =>
                new VincularConversacionCommand(_whatsAppId, _conversacionId),
            _ => throw new ArgumentOutOfRangeException(nameof(comando), comando, null)
        }, circuito, alcance);

    internal static async Task<Result> EnviarAsync(
        ICommandBase command, CaeManagerDbContext circuito, IAlcanceDatosService alcance,
        IContextoOperativoConversacionService? contexto = null, Action<IServiceCollection>? ademas = null) =>
        await EnviarPeticionAsync((IBaseRequest)command, circuito, alcance, contexto, ademas);

    /// <summary>Como <see cref="EnviarAsync"/>, también para una consulta que devuelva un <see cref="Result"/>.</summary>
    internal static async Task<Result> EnviarPeticionAsync(
        IBaseRequest peticion, CaeManagerDbContext circuito, IAlcanceDatosService alcance,
        IContextoOperativoConversacionService? contexto = null, Action<IServiceCollection>? ademas = null,
        CancellationToken cancellationToken = default)
    {
        var servicios = new ServiceCollection();
        foreach (var registro in Aplicacion.Value)
            ((IServiceCollection)servicios).Add(registro);
        servicios.AddSingleton<IUnitOfWork>(circuito);
        servicios.AddSingleton<ITransaccionDeComando>(new TransaccionQueVaciaElContexto(circuito));
        servicios.AddSingleton<IBloqueoAccesoEfectivo, SinRetenerElAcceso>();
        servicios.AddSingleton<IDescarteCambiosPendientes>(circuito);
        servicios.AddSingleton<IConversacionRepository>(new ConversacionRepository(circuito));
        servicios.AddSingleton<IPropuestaRecordatorioConversacionRepository>(new PropuestaRecordatorioConversacionRepository(circuito));
        servicios.AddSingleton<IEventoConversacionRepository>(new EventoConversacionRepository(circuito));
        servicios.AddSingleton<IContactoWhatsAppRepository>(new ContactoWhatsAppRepository(circuito));
        servicios.AddSingleton(Doble.De<IDirectorioUsuariosService>());
        var cuentas = Doble.De<IDirectorioDestinosCartera>(new DestinoCartera(true, "Administrador", null, false));
        servicios.AddSingleton(cuentas);
        servicios.AddSingleton(new ResponsableBuzonElegible(
            cuentas,
            Doble.De<IDirectorioEquipoCoordinador>(), circuito, circuito, circuito, new TenantDelCircuito(circuito)));
        servicios.AddSingleton(contexto ?? Doble.De<IContextoOperativoConversacionService>());
        servicios.AddSingleton(alcance);
        servicios.AddSingleton(alcance as IInvalidadorAlcance ?? new InvalidadorAlcanceInerte());
        servicios.AddSingleton<INotaInternaConversacionRepository>(new NotaInternaConversacionRepository(circuito));
        servicios.AddSingleton<ICurrentUserService, GestorCae>();
        AgregarEnvio(servicios, circuito);
        ademas?.Invoke(servicios);
        if (peticion is AsignarClienteConversacionCommand asignacion)
        {
            var empresa = Empresa.CrearComoCliente("Cliente de prueba", "B12345674", false, null, null);
            typeof(Entity).GetProperty(nameof(Entity.Id))!.SetValue(empresa, asignacion.ClienteId);
            servicios.AddSingleton(Doble.De<IEmpresaRepository>(empresa));
        }

        await using var proveedor = servicios.BuildServiceProvider();
        await using var ambito = proveedor.CreateAsyncScope();
        return (Result)(await ambito.ServiceProvider.GetRequiredService<ISender>().Send((object)peticion, cancellationToken))!;
    }

    /// <summary>
    /// Lo que piden los Commands que envían, con los repositorios y el registro de la salida reales, que guarda en el mismo
    /// circuito. Sin buzón conectado, el correo sale por el remitente simulado y no llama a ningún proveedor.
    /// </summary>
    private static void AgregarEnvio(IServiceCollection servicios, CaeManagerDbContext circuito)
    {
        servicios.AddSingleton<IComunicacionesQueryContext>(circuito);
        servicios.AddSingleton<IEmpresasQueryContext>(circuito);
        servicios.AddSingleton<ICentrosQueryContext>(circuito);
        servicios.AddSingleton<ITrabajadoresQueryContext>(circuito);
        servicios.AddSingleton<IVisitasQueryContext>(circuito);
        servicios.AddSingleton(Doble.De<IPendientesDeReclamacionService>());
        servicios.AddSingleton<IIntegracionesQueryContext>(circuito);
        servicios.AddSingleton<IConexionIntegracionRepository>(new ConexionIntegracionRepository(circuito));
        servicios.AddSingleton<ICredencialIntegracionRepository>(new CredencialIntegracionRepository(circuito));
        servicios.AddSingleton<ILineaWhatsAppRepository>(new LineaWhatsAppRepository(circuito));
        var auditoria = new RegistroAccesoDatoSensibleRepository(circuito, NullLogger<RegistroAccesoDatoSensibleRepository>.Instance);
        servicios.AddSingleton<IRegistroAccesoDatoSensibleRepository>(auditoria);
        servicios.AddSingleton<IRegistroExportacionService>(new RegistroExportacionService(
            Doble.De<IActorAuditoria>(ActorAuditoria.SinResolver), auditoria));
        servicios.AddSingleton(Options.Create(new ComunicacionesRemitenteOptions { PermitirRemitenteSimulado = true }));
        servicios.AddSingleton(Doble.De<IFileStorageService>());
        servicios.AddSingleton<IRegistroArchivosPendientes, ApunteSinEfecto>();
        servicios.AddSingleton(Doble.De<IResolucionParticipanteConversacionService>());
        servicios.AddSingleton(Doble.De<IMicrosoft365GraphClient>());
        servicios.AddSingleton(Doble.De<IWhatsAppCloudApiClient>());
        servicios.AddSingleton(Doble.De<ICriterioDeOutbound>(false));
        servicios.AddSingleton<AccesoGraphService>();
        servicios.AddSingleton<IActorAuditoria, ActorDelCircuito>();
        servicios.AddSingleton<ITenantActual>(new TenantDelCircuito(circuito));
    }

    /// <summary>El real escribe con SQL de PostgreSQL. Que apunta de verdad lo mide <c>ArchivosPendientesDeReferenciaRlsTests</c>.</summary>
    private sealed class ApunteSinEfecto : IRegistroArchivosPendientes
    {
        public Task<bool> ReservarParaPurgaAsync(Guid tenantId, string clave, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task ApuntarAsync(Guid tenantId, string clave, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>El Tenant con el que el contexto filtra y sella: en la aplicación los dos salen del mismo servicio.</summary>
    private sealed class TenantDelCircuito(CaeManagerDbContext circuito) : ITenantActual
    {
        public Guid? TenantId => circuito.TenantPropietarioId;
    }

    /// <summary>Como el real, lee en cada llamada la cuenta con la que está abierto el circuito.</summary>
    private sealed class ActorDelCircuito(ICurrentUserService cuenta) : IActorAuditoria
    {
        public async Task<ActorAuditoria> ObtenerAsync() =>
            new(await cuenta.ObtenerUsuarioActualIdAsync(), null, TipoViaAcceso.Normal, null);

        public ActorAuditoria? ObtenerSiYaEstaResuelto() => null;
    }

    /// <summary>SQLite no tiene FOR SHARE ni candados. Lo que retiene la real lo mide <c>EscrituraConVisibilidadBajoRlsTests</c>.</summary>
    internal sealed class SinRetenerElAcceso : IBloqueoAccesoEfectivo
    {
        public Task<Result<EquipoBloqueado>> BloquearAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Exito(new EquipoBloqueado(null, new HashSet<Guid>())));

        public Task<Result<EquipoBloqueado>> BloquearCuentaAsync(
            Guid usuarioId, Guid tenantOrigenId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Exito(new EquipoBloqueado(usuarioId, new HashSet<Guid> { usuarioId })));
    }

    /// <summary>
    /// Como la real si la operación falla, pero sin transacción: SQLite no deja que otro circuito escriba durante ella por la
    /// misma conexión. Que dos se esperen lo mide <c>VincularConversacionCommandTests</c> con PostgreSQL.
    /// </summary>
    private sealed class TransaccionQueVaciaElContexto(CaeManagerDbContext circuito) : ITransaccionDeComando
    {
        public async Task<Result> EjecutarAsync(
            Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            var terminada = false;
            try
            {
                var resultado = await operacion(cancellationToken);
                terminada = resultado.EsExitoso;
                return resultado;
            }
            finally
            {
                if (!terminada)
                    circuito.ChangeTracker.Clear();
            }
        }
    }

    private sealed class GestorCae : ICurrentUserService
    {
        private readonly Guid _id = Guid.NewGuid();

        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(_id);

        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("GestorCae");

        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>("GestorCae");

        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(null);

        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    /// <summary>El error de siempre para lo que no se ve, y nada escrito: ni por el Command ni pendiente en el circuito.</summary>
    private async Task DebeSerNoEncontradaAsync(
        string comando, CaeManagerDbContext circuito, Result resultado, IReadOnlyList<string> antes)
    {
        resultado.EsFallido.Should().BeTrue();
        (resultado.Error.Codigo, resultado.Error.Mensaje).Should().Be(comando switch
        {
            VincularOrigen or VincularCerradaOrigen => ("Conversacion.NoEncontrada", "No encontramos la conversación de origen."),
            VincularDestino or VincularCerradaDestino => ("Conversacion.DestinoNoEncontrado", "No encontramos la conversación de destino."),
            _ => ("Conversacion.NoEncontrada", "No encontramos esta conversación.")
        });
        await DebeQuedarSinEscribirAsync(circuito, antes);
    }

    private async Task DebeSerConflictoAsync(CaeManagerDbContext circuito, Result resultado, IReadOnlyList<string> antes)
    {
        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        await DebeQuedarSinEscribirAsync(circuito, antes);
    }

    private async Task DebeQuedarSinEscribirAsync(CaeManagerDbContext circuito, IReadOnlyList<string> antes)
    {
        (await circuito.SaveChangesAsync()).Should().Be(0, "no queda nada pendiente en el circuito");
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
            .. (await lectura.NotasInternasConversacion.AsNoTracking().OrderBy(n => n.Id).ToListAsync()).Select(n => $"{n.Id} {n.ConversacionId}"),
            .. (await lectura.PropuestasRecordatorioConversacion.AsNoTracking().ToListAsync()).Select(p => $"{p.Id} {p.Estado} {p.Version}"),
            .. (await lectura.ContactosWhatsApp.AsNoTracking().ToListAsync()).Select(c => $"{c.Telefono} {c.ClienteId}"),
            .. (await lectura.EventosConversacion.AsNoTracking().OrderBy(e => e.Id).ToListAsync()).Select(e => $"{e.Id} {e.Tipo}")
        ];
    }
}
