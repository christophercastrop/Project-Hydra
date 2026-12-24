using CaeManager.Application.Clientes;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Comunicaciones;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CaeManager.Application.Tests.Integraciones;

/// <summary>
/// A quién se asigna una conversación nueva de WhatsApp: solo a quien puede atender al Cliente empresarial de esa conversación,
/// con la regla real de <see cref="ResponsableBuzonElegible"/>, que es la misma del correo. Quien no puede se descarta y se
/// sigue con el siguiente; si no queda nadie, la conversación entra sin asignar y el mensaje no se pierde.
/// </summary>
public class AsignacionDeConversacionesDeWhatsAppTests
{
    private const string Telefono = "+34600111222";
    private const string PhoneNumberId = "111222333";

    private static readonly DestinoCartera Desactivada = new(false, "Administrador", null, false);
    private static readonly DestinoCartera SinRolDeGestion = new(true, "Consulta", null, false);

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly ConexionIntegracionRepositorioFalso _conexiones = new();
    private readonly LineaWhatsAppRepositorioFalso _lineas = new();
    private readonly ConversacionRepositorioFalso _conversaciones = new();
    private readonly ContactoWhatsAppRepositorioFalso _contactos = new();
    private readonly EmpresaRepositorioFalso _empresas = new();
    private readonly CuentasActivasSalvo _cuentas = new();
    private readonly Registro _registro = new();
    private OperacionesEnMemoria _operaciones = new([], []);
    private Empresa[] _clientesEmpresarialesDelTenant = [];

    [Theory]
    [InlineData("no alcanzable")]
    [InlineData("desactivada")]
    [InlineData("sin rol de gestión")]
    public async Task Una_linea_con_gestor_fijo_que_no_puede_atender_deja_la_conversacion_sin_asignar(string caso)
    {
        var fijo = Guid.NewGuid();
        _cuentas.Distintas[fijo] = caso switch { "desactivada" => Desactivada, "sin rol de gestión" => SinRolDeGestion, _ => null };

        var conversacion = await IngerirAsync(Linea(ModoAsignacionLinea.GestorFijo, fijo));

        conversacion.EjecutivoAsignadoId.Should().BeNull();
        conversacion.Mensajes.Should().ContainSingle(m => m.Direccion == DireccionMensaje.Entrante, "el mensaje entra igual");
        _registro.Avisos.Should().ContainSingle(a => a.Contains(fijo.ToString()), "alguien tiene que poder saber por qué quedó sin asignar");
    }

    [Fact]
    public async Task El_grupo_descarta_a_quien_no_puede_atender_y_sigue_por_carga_con_el_siguiente()
    {
        var (desactivado, siguiente, masOcupado) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        _cuentas.Distintas[desactivado] = Desactivada;
        var conexion = Linea(ModoAsignacionLinea.PoolInbound, grupo: [desactivado, masOcupado, siguiente]);
        ConCarga(conexion, siguiente, 1);
        ConCarga(conexion, masOcupado, 2);

        (await IngerirAsync(conexion)).EjecutivoAsignadoId.Should().Be(siguiente);
    }

    [Fact]
    public async Task Un_grupo_en_el_que_nadie_puede_atender_deja_la_conversacion_sin_asignar()
    {
        Guid[] grupo = [Guid.NewGuid(), Guid.NewGuid()];
        _cuentas.Distintas[grupo[0]] = null;
        _cuentas.Distintas[grupo[1]] = SinRolDeGestion;

        var conversacion = await IngerirAsync(Linea(ModoAsignacionLinea.PoolInbound, grupo: grupo));

        conversacion.EjecutivoAsignadoId.Should().BeNull();
        conversacion.Mensajes.Should().ContainSingle();
        foreach (var miembro in grupo)
            _registro.Avisos.Should().ContainSingle(a => a.Contains(miembro.ToString()));
    }

    [Theory]
    [InlineData(ModoAsignacionLinea.GestorFijo)]
    [InlineData(ModoAsignacionLinea.PoolInbound)]
    public async Task Si_el_Gestor_CAE_del_contacto_conocido_no_puede_atender_decide_la_linea(ModoAsignacionLinea modo)
    {
        var (gestorDelContacto, deLaLinea) = (Guid.NewGuid(), Guid.NewGuid());
        _cuentas.Distintas[gestorDelContacto] = Desactivada;
        var cliente = ContactoDe("Acme SL", "B12345674", gestorDelContacto);

        var conversacion = await IngerirAsync(Linea(modo, deLaLinea, [deLaLinea]));

        conversacion.EjecutivoAsignadoId.Should().Be(deLaLinea);
        conversacion.ClienteId.Should().Be(cliente.Id, "descartar a la persona no cambia de quién es la conversación");
    }

    /// <summary>La línea está dedicada a un Cliente empresarial y escribe el contacto conocido de otro.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_contacto_conocido_cuenta_el_acceso_a_su_Cliente_empresarial_y_no_al_de_la_conexion(bool alcanzaAlDelContacto)
    {
        var gestor = Guid.NewGuid();
        _cuentas.Distintas[gestor] = new DestinoCartera(true, "GestorCae", null, false, _tenant);
        _operaciones = ResponsableBuzonElegibleDePrueba.CarteraUniversal(_tenant, gestor);
        var delContacto = ContactoDe("Acme SL", "B12345674", gestorId: null);
        var deLaConexion = ResponsableBuzonElegibleDePrueba.ClienteEmpresarial();
        _clientesEmpresarialesDelTenant = [alcanzaAlDelContacto ? delContacto : deLaConexion];

        var conversacion = await IngerirAsync(Linea(ModoAsignacionLinea.GestorFijo, gestor, clienteEmpresarial: deLaConexion.Id));

        conversacion.ClienteId.Should().Be(delContacto.Id);
        conversacion.EjecutivoAsignadoId.Should().Be(alcanzaAlDelContacto ? gestor : null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sin_contacto_conocido_cuenta_el_acceso_al_Cliente_empresarial_de_la_conexion(bool conCartera)
    {
        var gestor = Guid.NewGuid();
        _cuentas.Distintas[gestor] = new DestinoCartera(true, "GestorCae", null, false, _tenant);
        if (conCartera) _operaciones = ResponsableBuzonElegibleDePrueba.CarteraUniversal(_tenant, gestor);
        var deLaConexion = ResponsableBuzonElegibleDePrueba.ClienteEmpresarial();
        _clientesEmpresarialesDelTenant = [deLaConexion];

        var conversacion = await IngerirAsync(Linea(ModoAsignacionLinea.GestorFijo, gestor, clienteEmpresarial: deLaConexion.Id));

        conversacion.EjecutivoAsignadoId.Should().Be(conCartera ? gestor : null);
    }

    /// <summary>Un evento que ya falló guarda cada mensaje por separado, y en el último intento reduce lo que hace con él.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(EventoWebhook.MaximoIntentos - 1)]
    public async Task Al_reintentar_un_evento_se_asigna_con_la_misma_regla(int fallosPrevios)
    {
        var (desactivado, siguiente) = (Guid.NewGuid(), Guid.NewGuid());
        _cuentas.Distintas[desactivado] = Desactivada;
        var conexion = Linea(ModoAsignacionLinea.PoolInbound, grupo: [desactivado, siguiente]);
        ConCarga(conexion, siguiente, 1);

        (await IngerirAsync(conexion, fallosPrevios)).EjecutivoAsignadoId.Should().Be(siguiente);
    }

    /// <summary>No poder leer las cuentas no es que nadie pueda atender: el evento queda para reintentarse y entonces se asigna.</summary>
    [Fact]
    public async Task Si_no_se_pueden_leer_las_cuentas_el_evento_se_reintenta_y_no_entra_sin_asignar()
    {
        var gestor = Guid.NewGuid();
        var conexion = Linea(ModoAsignacionLinea.GestorFijo, gestor);
        var evento = new EventoWebhook(conexion.Id, "{}");
        _cuentas.FalloAlLeer = new InvalidOperationException("Corte de la base de datos.");

        await CrearServicio(ConUnMensaje()).ProcesarAsync(evento, CancellationToken.None);

        evento.Intentos.Should().Be(1);
        evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente);
        _conversaciones.Conversaciones.Should().BeEmpty();

        _cuentas.FalloAlLeer = null;
        await CrearServicio(ConUnMensaje()).ProcesarAsync(evento, CancellationToken.None);

        _conversaciones.Conversaciones.Should().ContainSingle().Which.EjecutivoAsignadoId.Should().Be(gestor);
    }

    private static WhatsAppCloudApiClientFalso ConUnMensaje() => new()
    {
        NotificacionADevolver = new NotificacionWhatsAppDto(
            PhoneNumberId, [new("wamid.1", Telefono, "Contacto", "text", "Hola", null, null, null, DateTime.UtcNow)], []),
    };

    private IngestaWebhookWhatsAppService CrearServicio(WhatsAppCloudApiClientFalso whatsApp) =>
        new(_conexiones, _lineas, _conversaciones, _contactos, _empresas, whatsApp,
            new FileStorageServiceFalso(), new UnitOfWorkFalso(), new AlertaCriticaServiceFalso(), _registro,
            new IntencionConversacionServiceFalso(), new DescarteCambiosPendientesFalso(_conversaciones), new EventoWebhookRepositorioFalso(),
            ResponsableBuzonElegibleDePrueba.ConCuentas(
                _cuentas, _operaciones, _tenant, ResponsableBuzonElegibleDePrueba.EmpresasDelTenant(_clientesEmpresarialesDelTenant)));

    /// <summary>Ingiere un mensaje del teléfono y devuelve la conversación nueva a la que fue.</summary>
    private async Task<Conversacion> IngerirAsync(ConexionIntegracion conexion, int fallosPrevios = 0)
    {
        var evento = new EventoWebhook(conexion.Id, "{}");
        for (var i = 0; i < fallosPrevios; i++) evento.RegistrarFallo("Corte de la base de datos.");
        evento.Intentos.Should().Be(fallosPrevios, "control del instrumento");

        await CrearServicio(ConUnMensaje()).ProcesarAsync(evento, CancellationToken.None);

        evento.Estado.Should().Be(EstadoEventoWebhook.Completado, "descartar a alguien no es un fallo de la ingesta");
        return _conversaciones.Conversaciones.Single(c => c.TelefonoContacto == Telefono);
    }

    private ConexionIntegracion Linea(
        ModoAsignacionLinea modo, Guid? gestorFijo = null, IReadOnlyList<Guid>? grupo = null, Guid? clienteEmpresarial = null)
    {
        var conexion = new ConexionIntegracion("+34686543364", "Línea de prueba", clienteEmpresarial, ProveedorIntegracion.WhatsApp);
        var linea = new LineaWhatsApp(conexion.Id, PhoneNumberId, "waba-1", "+34686543364", "token", modo,
            modo == ModoAsignacionLinea.GestorFijo ? gestorFijo : null);
        if (modo == ModoAsignacionLinea.PoolInbound) linea.ReemplazarMiembrosPool(grupo ?? []);
        _conexiones.Agregar(conexion);
        _lineas.Agregar(linea);
        return conexion;
    }

    private Empresa ContactoDe(string nombre, string cif, Guid? gestorId)
    {
        var cliente = Empresa.CrearComoCliente(nombre, cif, false, null, gestorId);
        _empresas.Empresas.Add(cliente);
        _contactos.Agregar(new ContactoWhatsApp(Telefono, cliente.Id));
        return cliente;
    }

    private void ConCarga(ConexionIntegracion conexion, Guid usuario, int vivas)
    {
        for (var i = 0; i < vivas; i++)
            _conversaciones.Agregar(Conversacion.CrearWhatsApp($"+3499988877{_conversaciones.Conversaciones.Count}", conexion.Id, null, usuario));
    }

    private sealed class Registro : ILogger<IngestaWebhookWhatsAppService>
    {
        public List<string> Avisos { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Avisos.Add(formatter(state, exception));
        }
    }
}