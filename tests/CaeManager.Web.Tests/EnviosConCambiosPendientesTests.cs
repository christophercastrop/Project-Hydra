using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.AprobarRecordatorioConversacion;
using CaeManager.Application.Comunicaciones.Commands.CrearNotaInternaConversacion;
using CaeManager.Application.Comunicaciones.Commands.MigrarConversacionACorreo;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacionWhatsApp;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Enviar un mensaje no guarda lo que el circuito tuviera pendiente en otra cosa: se rechaza antes de llamar al proveedor. Lo
/// que el propio envío deja pendiente (la credencial del buzón, renovada al pedir el token) no lo detiene, y un mensaje que el
/// proveedor ya aceptó se registra. Por MediatR y con el <see cref="CaeManagerDbContext"/> real; solo el proveedor es un doble.
/// </summary>
public class EnviosConCambiosPendientesTests : HiloReasignadoEnOtroCircuito
{
    private const string Correo = "Responder por correo";
    private const string WhatsApp = "Responder por WhatsApp";
    private const string Migracion = "Migrar a correo";
    private const string Recordatorio = "Aprobar el recordatorio";
    private const string Texto = "Buenos días: revisamos la documentación recibida y os contestamos esta misma semana.";
    private const string RefrescoInicial = "refresco-inicial";

    private readonly IMicrosoft365GraphClient _graph = DispatchProxy.Create<IMicrosoft365GraphClient, Proveedor>();
    private readonly IWhatsAppCloudApiClient _meta = DispatchProxy.Create<IWhatsAppCloudApiClient, Proveedor>();
    private Guid _hiloId;
    private Guid _otroHiloId;
    private Guid _buzonId;
    private Guid _otroBuzonId;
    private Guid _propuestaId;

    public static TheoryData<string> Vias => new([Correo, WhatsApp, Migracion, Recordatorio]);

    /// <summary>El token del buzón está caducado en todas las pruebas: cada envío por correo renueva la credencial antes de salir.</summary>
    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Sin_nada_ajeno_pendiente_el_mensaje_sale_y_se_registra_con_la_credencial_renovada(string via)
    {
        await using var circuito = await AbrirAsync(via);

        (await EnviarAsync(via, circuito)).EsExitoso.Should().BeTrue();

        ProveedorDe(via).Aceptados.Should().Be(1);
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
        (await lectura.CredencialesIntegracion.SingleAsync(c => c.ConexionIntegracionId == _buzonId)).RefreshToken
            .Should().Be(via == WhatsApp ? RefrescoInicial : Proveedor.RefrescoNuevo);
        if (via == Recordatorio)
            (await lectura.PropuestasRecordatorioConversacion.SingleAsync()).Estado.Should().Be(EstadoPropuestaRecordatorio.Aprobada);
    }

    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Con_cambios_sin_guardar_en_otra_conversacion_no_sale_ni_los_guarda_ni_los_pierde(string via)
    {
        await using var circuito = await AbrirAsync(via);
        var ajena = circuito.Conversaciones.Local.Single(c => c.Id == _otroHiloId);
        var ejecutivo = Guid.NewGuid();
        ajena.Asignar(ejecutivo);

        var resultado = await EnviarAsync(via, circuito);

        await NadaHaSalidoAsync(via, resultado);
        ajena.EjecutivoAsignadoId.Should().Be(ejecutivo);
        circuito.Entry(ajena).State.Should().Be(EntityState.Modified);
    }

    /// <summary>Lo ajeno aparece con la puerta ya abierta y la salida registrada: lo ve la comprobación pegada al envío.</summary>
    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Con_un_cambio_ajeno_que_aparece_antes_de_llamar_al_proveedor_tampoco_sale(string via)
    {
        await using var circuito = await AbrirAsync(via);

        var resultado = await EnviarAsync(via, circuito,
            () => circuito.Conversaciones.Local.Single(c => c.Id == _otroHiloId).Asignar(Guid.NewGuid()));

        await NadaHaSalidoAsync(via, resultado);
    }

    [Fact]
    public async Task La_credencial_pendiente_de_otra_conexion_si_es_un_cambio_ajeno()
    {
        await using var circuito = await AbrirAsync(Correo);
        var otra = await circuito.CredencialesIntegracion.SingleAsync(c => c.ConexionIntegracionId == _otroBuzonId);

        var resultado = await EnviarAsync(Correo, circuito, () => otra.ActualizarRefreshToken("de-otra-operacion"));

        await NadaHaSalidoAsync(Correo, resultado);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.CredencialesIntegracion.SingleAsync(c => c.ConexionIntegracionId == _otroBuzonId)).RefreshToken.Should().Be(RefrescoInicial);
    }

    /// <summary>
    /// Con el mensaje ya aceptado y sin registrar, otra persona añade una nota a la misma conversación. Ni esa nota ni, antes,
    /// la aprobación del recordatorio renuevan la versión, así que el registro no choca.
    /// </summary>
    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Un_mensaje_ya_aceptado_se_registra_aunque_otra_persona_cree_una_nota_entre_medias(string via)
    {
        await using var circuito = await AbrirAsync(via);
        var inicial = await VersionAsync();
        Guid? alAceptar = null;
        ProveedorDe(via).AlAceptar = async () =>
        {
            await using var otro = CrearContexto(_tenant);
            (await EscriturasTrasReasignarElHiloEnOtroCircuitoTests.EnviarAsync(
                new CrearNotaInternaConversacionCommand(_hiloId, "Llamar antes de las diez."), otro, Cartera)).EsExitoso.Should().BeTrue();
            alAceptar = await VersionAsync();
        };

        (await EnviarAsync(via, circuito)).EsExitoso.Should().BeTrue();

        alAceptar.Should().Be(inicial, "comparar la versión no la renueva");
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
        (await lectura.NotasInternasConversacion.CountAsync(n => n.ConversacionId == _hiloId)).Should().Be(1);
    }

    /// <summary>La credencial que renovó un envío rechazado no queda como cambio ajeno: el reintento en el mismo circuito sale.</summary>
    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Tras_un_rechazo_del_proveedor_el_reintento_en_el_mismo_circuito_sale(string via)
    {
        await using var circuito = await AbrirAsync(via);
        ProveedorDe(via).RechazaElSiguiente = true;
        (await EnviarAsync(via, circuito)).EsFallido.Should().BeTrue();
        ProveedorDe(via).Aceptados.Should().Be(0);

        (await EnviarAsync(via, circuito)).EsExitoso.Should().BeTrue();

        ProveedorDe(via).Aceptados.Should().Be(1);
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
    }

    private async Task NadaHaSalidoAsync(string via, Result resultado)
    {
        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Conversacion.CambiosSinGuardar");
        ProveedorDe(via).Aceptados.Should().Be(0);
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(0);
        (await lectura.Conversaciones.SingleAsync(c => c.Id == _otroHiloId)).EjecutivoAsignadoId.Should().BeNull();
        if (via == Recordatorio)
            (await lectura.PropuestasRecordatorioConversacion.SingleAsync()).Estado
                .Should().Be(EstadoPropuestaRecordatorio.Pendiente, "se puede volver a aprobar");
    }

    private Task<int> SalientesAsync(CaeManagerDbContext lectura) =>
        lectura.Mensajes.CountAsync(m => m.ConversacionId == _hiloId && m.Direccion == DireccionMensaje.Saliente);

    private async Task<Guid> VersionAsync()
    {
        await using var lectura = CrearContexto(_tenant);
        return (await lectura.Conversaciones.SingleAsync(c => c.Id == _hiloId)).Version;
    }

    private Proveedor ProveedorDe(string via) => via == WhatsApp ? (Proveedor)(object)_meta : (Proveedor)(object)_graph;

    /// <summary>El hilo por el que se envía, otro del mismo Cliente empresarial y dos buzones, cargados en el circuito devuelto.</summary>
    private async Task<CaeManagerDbContext> AbrirAsync(string via)
    {
        var ahora = DateTime.UtcNow;
        await using (var siembra = CrearContexto(_tenant))
        {
            // Migrar elige el buzón del Cliente empresarial antes que el general.
            var buzon = Buzon("cae@ejemplo.es", _clienteEmpresarialEnCartera);
            var otroBuzon = Buzon("general@ejemplo.es", null);
            var linea = new ConexionIntegracion("+34600000001", "Línea", _clienteEmpresarialEnCartera, ProveedorIntegracion.WhatsApp);
            (_buzonId, _otroBuzonId) = (buzon.Id, otroBuzon.Id);
            siembra.AddRange(buzon, otroBuzon, linea,
                new CredencialIntegracion(buzon.Id, RefrescoInicial), new CredencialIntegracion(otroBuzon.Id, RefrescoInicial),
                new LineaWhatsApp(linea.Id, "111222333", "waba-1", "+34600000001", "token", ModoAsignacionLinea.GestorFijo, Guid.NewGuid()));

            var otroHilo = new Conversacion("Otro hilo", _clienteEmpresarialEnCartera);
            _otroHiloId = otroHilo.Id;
            siembra.Add(otroHilo);

            if (via is WhatsApp or Migracion)
            {
                var hilo = Conversacion.CrearWhatsApp("+34600000000", linea.Id, _clienteEmpresarialEnCartera, null);
                hilo.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.WhatsApp, "+34600000000", "Hola",
                    ahora.AddHours(via == WhatsApp ? -1 : -30), "wamid.1");
                _hiloId = hilo.Id;
                siembra.Add(hilo);
            }
            else
            {
                var hilo = await siembra.Conversaciones.SingleAsync(c => c.Id == _conversacionId);
                hilo.AsociarConexion(buzon.Id, "hilo-1");
                hilo.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "contacto@ejemplo.es", "Hola", ahora.AddMinutes(1), "msg-1");
                _hiloId = hilo.Id;
                if (via == Recordatorio)
                {
                    hilo.CambiarEstado(EstadoConversacion.EsperandoRespuestaExterna, ahora.AddDays(-20)).EsExitoso.Should().BeTrue();
                    var propuesta = PropuestaRecordatorioConversacion.ProponerSiCorresponde(hilo, ahora, new CalendarioLaboralOperadorCae([]))!;
                    _propuestaId = propuesta.Id;
                    siembra.Add(propuesta);
                }
            }

            await siembra.SaveChangesAsync();
        }

        var circuito = CrearContexto(_tenant);
        await circuito.Conversaciones.LoadAsync();
        return circuito;
    }

    private static ConexionIntegracion Buzon(string direccion, Guid? clienteEmpresarialId)
    {
        var buzon = new ConexionIntegracion(direccion, "Buzón CAE", clienteEmpresarialId);
        buzon.FijarIdentidadBuzon("identidad-" + direccion);
        buzon.MarcarIdentidadVerificada(DateTime.UtcNow);
        return buzon;
    }

    /// <param name="trasRegistrarLaSalida">Se ejecuta entre la apertura de la puerta y la comprobación pegada al envío.</param>
    private Task<Result> EnviarAsync(string via, CaeManagerDbContext circuito, Action? trasRegistrarLaSalida = null) =>
        EscriturasTrasReasignarElHiloEnOtroCircuitoTests.EnviarAsync(via switch
        {
            Correo => new ResponderConversacionCommand(_hiloId, Texto),
            WhatsApp => new ResponderConversacionWhatsAppCommand(_hiloId, Texto),
            Migracion => new MigrarConversacionACorreoCommand(_hiloId, "contacto@ejemplo.es", Texto),
            Recordatorio => new AprobarRecordatorioConversacionCommand(_hiloId, _propuestaId, Texto),
            _ => throw new ArgumentOutOfRangeException(nameof(via), via, null)
        }, circuito, Cartera, ademas: servicios =>
        {
            servicios.AddSingleton(_graph);
            servicios.AddSingleton(_meta);
            if (trasRegistrarLaSalida is not null)
            {
                var real = (IRegistroExportacionService)servicios.Last(s => s.ServiceType == typeof(IRegistroExportacionService)).ImplementationInstance!;
                servicios.AddSingleton<IRegistroExportacionService>(new RegistroConAviso(real, trasRegistrarLaSalida));
            }
        });

    private sealed class RegistroConAviso(IRegistroExportacionService real, Action alTerminar) : IRegistroExportacionService
    {
        public async Task RegistrarAsync(
            string entidadTipo, int filas, IReadOnlyDictionary<string, string> criterios, CancellationToken cancellationToken = default)
        {
            await real.RegistrarAsync(entidadTipo, filas, criterios, cancellationToken);
            alTerminar();
        }
    }

    /// <summary>
    /// Microsoft 365 o Meta. Como el cliente real de Graph, vuelve a pasar la puerta del Command justo antes de aceptar;
    /// <see cref="AlAceptar"/> ocurre con el mensaje ya fuera y sin registrar.
    /// </summary>
    public class Proveedor : DispatchProxy
    {
        public const string RefrescoNuevo = "refresco-nuevo";

        public int Aceptados { get; private set; }

        public bool RechazaElSiguiente { get; set; }

        public Func<Task>? AlAceptar { get; set; }

        protected override object? Invoke(MethodInfo? metodo, object?[]? argumentos)
        {
            var puerta = argumentos!.OfType<Func<CancellationToken, Task<bool>>>().SingleOrDefault();
            return metodo!.Name switch
            {
                nameof(IMicrosoft365GraphClient.RefrescarTokensAsync) =>
                    Task.FromResult(Result.Exito(new TokensGraphDto("token", RefrescoNuevo, DateTime.UtcNow.AddHours(1)))),
                nameof(IMicrosoft365GraphClient.EnviarRespuestaAsync) => AceptarAsync<string?>("enviado-1", puerta),
                nameof(IMicrosoft365GraphClient.EnviarNuevoMensajeAsync) =>
                    AceptarAsync(new MensajeEnviadoGraphDto("enviado-1", "hilo-nuevo"), puerta),
                nameof(IWhatsAppCloudApiClient.EnviarTextoAsync) => AceptarAsync("wamid.enviado", puerta),
                _ => throw new NotSupportedException($"El proveedor de prueba no responde a {metodo.Name}.")
            };
        }

        private async Task<Result<T>> AceptarAsync<T>(T respuesta, Func<CancellationToken, Task<bool>>? puerta)
        {
            if (puerta is not null && !await puerta(CancellationToken.None))
                return Result.Fallo<T>(Error.Crear("Proveedor.NoEnviado", "La puerta no dejó salir el mensaje."));
            if (RechazaElSiguiente)
            {
                RechazaElSiguiente = false;
                return Result.Fallo<T>(Error.Crear("Proveedor.Rechazado", "El proveedor no aceptó el mensaje."));
            }

            Aceptados++;
            if (AlAceptar is not null)
                await AlAceptar();
            return Result.Exito(respuesta);
        }
    }
}
