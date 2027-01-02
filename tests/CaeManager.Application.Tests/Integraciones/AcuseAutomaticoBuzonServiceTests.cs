using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Comunicaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Application.Tests.Integraciones;

/// <summary>Solo con clientes falsos: ninguna prueba de este fichero envía un correo real.</summary>
public class AcuseAutomaticoBuzonServiceTests
{
    private const string Destinatario = "persona@ejemplo.test";

    private readonly ConexionIntegracion _conexion = new ConexionIntegracion("cae@ejemplo.test", "Buzón CAE").Verificada();
    private readonly ConversacionRepositorioFalso _conversaciones = new();
    private readonly CredencialIntegracionRepositorioFalso _credenciales = new();
    private readonly Microsoft365GraphClientFalso _graph = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly ConexionIntegracionRepositorioFalso _conexiones = new();
    private readonly DescarteCambiosPendientesFalso _descarte;
    private readonly RegistroDeAvisos<AcuseAutomaticoBuzonService> _log = new();

    public AcuseAutomaticoBuzonServiceTests()
    {
        _descarte = new(_conversaciones);
        _conexion.FijarAcuseAutomatico(true);
        _credenciales.Agregar(new CredencialIntegracion(_conexion.Id, "refresh"));
        _conexiones.Agregar(_conexion);
    }

    private AcuseAutomaticoBuzonService Servicio(
        RegistroExportacionFalso? registro = null, IUnitOfWork? unitOfWork = null, DescarteCambiosPendientesFalso? descarte = null) =>
        new(_conversaciones, _conexiones, _graph, new AccesoGraphService(_credenciales, _graph), registro ?? new RegistroExportacionFalso(),
            unitOfWork ?? _unitOfWork, new ActorAuditoriaFijoFalso(),
            new RegistroAcuseEnviado(_conversaciones, new ComunicacionesQueryContextFalso(), unitOfWork ?? _unitOfWork, descarte ?? _descarte,
                new ActorAuditoriaFijoFalso(), new TenantActualFijoFalso(), new CaeManager.Application.Tests.Clientes.TransaccionDeComandoFalsa(),
                NullLogger<RegistroAcuseEnviado>.Instance), _log);

    private AcusePendiente Pendiente(string mensajeExternoId = "msg-1", string hilo = "hilo-1", string remitente = Destinatario)
    {
        var conversacion = new Conversacion("Asunto del correo");
        conversacion.AsociarConexion(_conexion.Id, hilo);
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, remitente, "Cuerpo del correo", DateTime.UtcNow);
        _conversaciones.Agregar(conversacion);
        // Lo leído es lo guardado: soltar los cambios pendientes quita lo que se añada después.
        _ = _conversaciones.ObtenerActualPorIdAsync(conversacion.Id);
        return new AcusePendiente(_conexion, conversacion, mensajeExternoId, remitente);
    }

    private static Mensaje MensajeDelAcuse(AcusePendiente acuse) =>
        acuse.Conversacion.Mensajes.Single(m => m.Direccion == DireccionMensaje.Saliente);

    [Fact]
    public async Task El_acuse_sale_como_respuesta_al_correo_con_la_plantilla_y_queda_como_automatico()
    {
        var acuse = Pendiente();

        await Servicio().EnviarAsync([acuse], CancellationToken.None);

        _graph.VecesEnviado.Should().Be(1);
        _graph.UltimoMensajeExternoIdRespondido.Should().Be("msg-1");
        _graph.UltimoCuerpoRespondido.Should().Be(PlantillaAcuseBuzon.CuerpoHtml);
        var mensaje = MensajeDelAcuse(acuse);
        mensaje.EsAutomatico.Should().BeTrue();
        mensaje.Remitente.Should().Be("cae@ejemplo.test");
        mensaje.Canal.Should().Be(CanalConversacion.Correo);
        _unitOfWork.VecesGuardado.Should().Be(2, "uno por el token renovado y otro por el mensaje");
    }

    /// <summary>
    /// Puerta justo antes de enviar: la conexión del acuse es la instancia que cargó la ingesta, y entre medias otro
    /// proceso la pasó a ConError (quizá otro Tenant ya reclamó el buzón). No sale nada.
    /// </summary>
    [Fact]
    public async Task Si_la_conexion_dejo_de_estar_operativa_en_la_base_el_acuse_no_sale()
    {
        var acuse = Pendiente();
        _conexiones.NoOperativasEnBase.Add(_conexion.Id);

        await Servicio().EnviarAsync([acuse], CancellationToken.None);

        _graph.VecesEnviado.Should().Be(0);
        acuse.Conversacion.Mensajes.Should().NotContain(m => m.Direccion == DireccionMensaje.Saliente);
    }

    /// <summary>Un buzón compartido no tiene credencial: el acuse sale por su dirección y con el token de aplicación de su directorio.</summary>
    [Fact]
    public async Task Con_un_buzon_compartido_el_acuse_sale_por_su_direccion_y_con_el_token_de_aplicacion_del_directorio()
    {
        var directorio = Guid.NewGuid().ToString("D");
        var compartido = ConexionIntegracion.CrearBuzonCompartido("piloto@tenant.com", "Buzón piloto", directorio, Guid.NewGuid()).Verificada();
        var conversacion = new Conversacion("Asunto del correo");
        conversacion.AsociarConexion(compartido.Id, "hilo-1");
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, Destinatario, "Cuerpo del correo", DateTime.UtcNow);
        _conversaciones.Agregar(conversacion);
        var acuse = new AcusePendiente(compartido, conversacion, "msg-1", Destinatario);
        _conexiones.Agregar(compartido);

        await Servicio().EnviarAsync([acuse], CancellationToken.None);

        _graph.VecesEnviado.Should().Be(1);
        _graph.BuzonesUsados.Should().ContainSingle().Which.Should().Be(new BuzonGraph("piloto@tenant.com", true));
        _graph.DirectoriosConTokenDeAplicacion.Should().Equal(directorio);
        _graph.VecesRefrescado.Should().Be(0, "no hay token delegado que refrescar");
        MensajeDelAcuse(acuse).Remitente.Should().Be("piloto@tenant.com");
    }

    [Fact]
    public async Task El_registro_de_salida_va_antes_del_envio_y_enmascara_la_direccion()
    {
        var enviadosAlRegistrar = -1;
        var registro = new RegistroExportacionFalso { AlRegistrar = () => enviadosAlRegistrar = _graph.VecesEnviado };

        await Servicio(registro).EnviarAsync([Pendiente()], CancellationToken.None);

        enviadosAlRegistrar.Should().Be(0);
        var fila = registro.Filas.Should().ContainSingle().Subject;
        fila.Criterios["origen"].Should().Be(nameof(OrigenSalidaComunicacion.AcuseAutomatico));
        fila.Criterios["conexionId"].Should().Be(_conexion.Id.ToString());
        fila.Criterios["destinatarios"].Should().Be("p***@ejemplo.test");
    }

    [Fact]
    public async Task Si_el_registro_de_salida_falla_no_sale_nada_y_el_fallo_no_vuelve_a_la_ingesta()
    {
        var acuse = Pendiente();

        await Servicio(new RegistroExportacionFalso { Falla = true }).EnviarAsync([acuse], CancellationToken.None);

        _graph.VecesEnviado.Should().Be(0);
        acuse.Conversacion.Mensajes.Should().ContainSingle();
        _descarte.VecesDescartado.Should().Be(1);
    }

    /// <summary>La verificación puede caducar entre la ingesta y el envío: sin ella, la dirección puede ser hoy otro buzón y no sale nada.</summary>
    [Fact]
    public async Task Sin_identidad_verificada_no_sale_el_acuse_ni_se_registra_salida()
    {
        var compartido = ConexionIntegracion.CrearBuzonCompartido("piloto@tenant.com", "Buzón piloto", Guid.NewGuid().ToString("D"), Guid.NewGuid());
        var conversacion = new Conversacion("Asunto del correo");
        conversacion.AsociarConexion(compartido.Id, "hilo-1");
        conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, Destinatario, "Cuerpo del correo", DateTime.UtcNow);
        _conversaciones.Agregar(conversacion);
        var registro = new RegistroExportacionFalso();

        await Servicio(registro).EnviarAsync([new AcusePendiente(compartido, conversacion, "msg-1", Destinatario)], CancellationToken.None);

        _graph.VecesEnviado.Should().Be(0);
        _graph.BuzonesUsados.Should().BeEmpty();
        registro.Filas.Should().BeEmpty();
        conversacion.Mensajes.Should().ContainSingle();
    }

    [Fact]
    public async Task Sin_token_no_sale_nada_y_el_fallo_no_vuelve_a_la_ingesta()
    {
        _graph.FallaRefresco = true;
        var acuse = Pendiente();

        await Servicio().EnviarAsync([acuse], CancellationToken.None);

        _graph.VecesEnviado.Should().Be(0);
        acuse.Conversacion.Mensajes.Should().ContainSingle();
    }

    [Fact]
    public async Task La_recuperacion_sin_token_no_gasta_ninguna_reserva_y_se_puede_reintentar()
    {
        var acuse = Pendiente();
        var intento = new IntentoDePrueba();
        var servicio = Servicio();
        _graph.FallaRefresco = true;
        Func<Task> recuperar = () => servicio.RecuperarAsync(acuse, intento);
        await recuperar.Should().ThrowAsync<InvalidOperationException>();
        intento.Reservas.Should().Be(0);
        _conversaciones.ReservasAcuse.Should().BeEmpty();
        _graph.VecesEnviado.Should().Be(0);

        _graph.FallaRefresco = false;
        await recuperar();
        intento.Reservas.Should().Be(1);
        intento.Finalizaciones.Should().Be(1);
        _graph.VecesEnviado.Should().Be(1);
    }

    private sealed class IntentoDePrueba : IIntentoSalidaIngesta
    {
        public int Reservas { get; private set; }
        public int Finalizaciones { get; private set; }
        public Task<bool> ReservarAsync() => Task.FromResult(++Reservas == 1);
        public Task FinalizarAsync()
        {
            Finalizaciones++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Un_envio_fallido_no_deja_mensaje_y_el_token_renovado_ya_esta_guardado()
    {
        _graph.FallaEnvio = true;
        var acuse = Pendiente();

        await Servicio().EnviarAsync([acuse], CancellationToken.None);

        acuse.Conversacion.Mensajes.Should().ContainSingle();
        _unitOfWork.VecesGuardado.Should().Be(1, "el token se guarda antes de enviar, y un envío fallido no añade nada");
    }

    [Fact]
    public async Task Si_el_token_renovado_no_se_puede_guardar_no_sale_nada()
    {
        var unitOfWork = new UnitOfWorkFalso { ExcepcionAlGuardar = new InvalidOperationException("base no disponible") };

        var envio = () => Servicio(unitOfWork: unitOfWork).EnviarAsync([Pendiente()], CancellationToken.None);

        await envio.Should().NotThrowAsync();
        _graph.VecesEnviado.Should().Be(0);
        _descarte.VecesDescartado.Should().Be(1);
    }

    /// <summary>
    /// El registro del primero falla con su correo ya fuera: se repite el registro, no el envío, y el segundo sale igual. Que
    /// el segundo quede guardado de verdad lo mide <c>AcusesDelLoteTrasUnChoqueTests</c>, con el contexto real.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_guardado_fallido_tras_enviar_se_reintenta_sin_reenviar_y_no_abandona_el_resto_del_lote(bool choqueDeVersion)
    {
        AcusePendiente[] lote = [Pendiente(), Pendiente("msg-2", "hilo-2", "otra@ejemplo.test")];
        Exception fallo = choqueDeVersion ? new DbUpdateConcurrencyException() : new InvalidOperationException("base no disponible");

        var envio = () => Servicio(unitOfWork: new UnitOfWorkQueFallaAlSegundoGuardado(fallo)).EnviarAsync(lote, CancellationToken.None);

        await envio.Should().NotThrowAsync();
        _graph.VecesEnviado.Should().Be(2, "uno por hilo");
        lote.Should().AllSatisfy(a => MensajeDelAcuse(a).EsAutomatico.Should().BeTrue());
        _descarte.VecesDescartado.Should().Be(1);
    }

    /// <summary>Lo que dejó a medias el primero saldría en el guardado del segundo, o su acuse saldría sin quedar registrado.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Tras_un_acuse_que_falla_el_siguiente_solo_sale_si_se_suelta_lo_pendiente(bool seSuelta)
    {
        AcusePendiente[] lote = [Pendiente(), Pendiente("msg-2", "hilo-2", "otra@ejemplo.test")];
        var descarte = new DescarteCambiosPendientesFalso(_conversaciones) { Liberado = !seSuelta };
        var guardados = 0;
        var unitOfWork = new UnitOfWorkConAviso(() => { if (++guardados == 1) throw new InvalidOperationException("base no disponible"); });

        await Servicio(unitOfWork: unitOfWork, descarte: descarte).EnviarAsync(lote, CancellationToken.None);

        descarte.VecesDescartado.Should().Be(1);
        _graph.VecesEnviado.Should().Be(seSuelta ? 1 : 0, "el primero falla antes de salir");
        _log.Entradas.Count(e => e.Texto.Contains("Quedan sin enviar 1 acuses")).Should().Be(seSuelta ? 0 : 1);
    }

    private sealed class UnitOfWorkConAviso(Action alGuardar) : IUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            alGuardar();
            return Task.FromResult(0);
        }
    }

    private sealed class UnitOfWorkQueFallaAlSegundoGuardado(Exception? fallo = null) : IUnitOfWork
    {
        private int _guardados;

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            ++_guardados == 2 ? throw fallo ?? new InvalidOperationException("base no disponible") : Task.FromResult(0);
    }

    public enum CambioDelSegundo
    {
        Eliminada,
        DeOtroTenant,
        LaRelecturaFalla
    }

    /// <summary>Lo que se carga antes del segundo acuse es lo que hay: si no sirve, ese no sale, deja traza y el tercero sigue.</summary>
    [Theory]
    [InlineData(CambioDelSegundo.Eliminada)]
    [InlineData(CambioDelSegundo.DeOtroTenant)]
    [InlineData(CambioDelSegundo.LaRelecturaFalla)]
    public async Task Un_acuse_cuya_conversacion_no_se_puede_recargar_se_salta_con_traza_y_el_siguiente_sale(CambioDelSegundo cambio)
    {
        AcusePendiente[] lote = [Pendiente(), Pendiente("msg-2", "hilo-2", "otra@ejemplo.test"), Pendiente("msg-3", "hilo-3", "tercera@ejemplo.test")];
        var segunda = lote[1].Conversacion;
        _conversaciones.AlReleer = id =>
        {
            if (id != segunda.Id)
                return;
            if (cambio == CambioDelSegundo.LaRelecturaFalla)
            {
                // El acuse del primero ya está guardado: el descarte que sigue no se lo lleva.
                _ = _conversaciones.ObtenerActualPorIdAsync(lote[0].Conversacion.Id);
                throw new InvalidOperationException("base no disponible");
            }

            if (cambio == CambioDelSegundo.Eliminada)
                _conversaciones.Conversaciones.Remove(segunda);
            else
                typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(segunda, Guid.NewGuid());
        };

        await Servicio().EnviarAsync(lote, CancellationToken.None);

        _graph.VecesEnviado.Should().Be(2);
        _graph.UltimoMensajeExternoIdRespondido.Should().Be("msg-3");
        segunda.Mensajes.Should().ContainSingle("solo el recibido");
        MensajeDelAcuse(lote[0]).Should().NotBeNull();
        MensajeDelAcuse(lote[2]).Should().NotBeNull();
        _log.Entradas.Should().ContainSingle(e => e.Nivel >= LogLevel.Warning).Which.Texto.Should().Contain(segunda.Id.ToString());
    }

    /// <summary>Las puertas de la ingesta que dependen de la conexión se vuelven a pasar con la que hay guardada.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_entre_dos_acuses_el_buzon_deja_de_enviarlos_o_desaparece_el_segundo_no_sale(bool desactivado)
    {
        _conexiones.AlLeerActual = _ =>
        {
            if (desactivado)
                _conexion.FijarAcuseAutomatico(false);
            else
                _conexiones.Conexiones.Clear();
        };

        await Servicio().EnviarAsync([Pendiente(), Pendiente("msg-2", "hilo-2", "otra@ejemplo.test")], CancellationToken.None);

        _graph.VecesEnviado.Should().Be(1);
        _conversaciones.ReservasAcuse.Should().ContainSingle("el que no sale no gasta el intervalo de su remitente");
        _log.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning);
    }

    [Fact]
    public async Task El_apagado_de_la_aplicacion_se_propaga_sin_contarse_como_fallo()
    {
        using var parada = new CancellationTokenSource();
        var registro = new RegistroExportacionFalso { AlRegistrar = () => throw new OperationCanceledException(parada.Token) };
        await parada.CancelAsync();

        var envio = () => Servicio(registro).EnviarAsync([Pendiente()], parada.Token);

        await envio.Should().ThrowAsync<OperationCanceledException>();
        _descarte.VecesDescartado.Should().Be(0);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(-23, false)]
    [InlineData(-25, true)]
    public async Task Un_remitente_recibe_como_mucho_un_acuse_por_buzon_en_el_intervalo(int horasDesdeElAnterior, bool sale)
    {
        _conversaciones.ReservasAcuse[(_conexion.Id, Destinatario)] = DateTime.UtcNow.AddHours(horasDesdeElAnterior);

        await Servicio().EnviarAsync([Pendiente()], CancellationToken.None);

        _graph.VecesEnviado.Should().Be(sale ? 1 : 0);
    }

    [Fact]
    public async Task El_tope_no_distingue_mayusculas_ni_cuenta_las_respuestas_de_una_persona()
    {
        var conAcuse = Pendiente("msg-0", "hilo-0");
        conAcuse.Conversacion.AgregarMensaje(
            DireccionMensaje.Saliente, CanalConversacion.Correo, _conexion.BuzonEmail, "<p>Una respuesta</p>", DateTime.UtcNow);

        await Servicio().EnviarAsync([Pendiente()], CancellationToken.None);
        _graph.VecesEnviado.Should().Be(1);

        await Servicio().EnviarAsync([Pendiente("msg-2", "hilo-2", "PERSONA@ejemplo.test")], CancellationToken.None);
        _graph.VecesEnviado.Should().Be(1);
    }

    [Fact]
    public async Task Si_Graph_acepta_y_el_guardado_falla_un_autorrespondedor_que_abre_hilos_no_recibe_otro_acuse()
    {
        // Sin cabeceras que lo delaten y con un hilo nuevo por respuesta: solo el tope por remitente corta la vuelta.
        await Servicio(unitOfWork: new UnitOfWorkQueFallaAlSegundoGuardado()).EnviarAsync([Pendiente()], CancellationToken.None);
        _graph.VecesEnviado.Should().Be(1);
        _descarte.VecesDescartado.Should().Be(1);

        await Servicio().EnviarAsync([Pendiente("msg-2", "hilo-2")], CancellationToken.None);
        await Servicio().EnviarAsync([Pendiente("msg-3", "hilo-3")], CancellationToken.None);

        _graph.VecesEnviado.Should().Be(1, "la reserva se confirmó antes de enviar y no depende del guardado posterior");
    }

    [Fact]
    public async Task La_reserva_va_antes_del_registro_de_salida_y_del_envio()
    {
        var reservasAlRegistrar = -1;
        var enviadosAlRegistrar = -1;
        var registro = new RegistroExportacionFalso
        {
            AlRegistrar = () =>
            {
                reservasAlRegistrar = _conversaciones.ReservasAcuse.Count;
                enviadosAlRegistrar = _graph.VecesEnviado;
            }
        };

        await Servicio(registro).EnviarAsync([Pendiente()], CancellationToken.None);

        reservasAlRegistrar.Should().Be(1);
        enviadosAlRegistrar.Should().Be(0);
    }

    [Fact]
    public async Task Si_la_reserva_falla_no_sale_nada_y_el_fallo_no_vuelve_a_la_ingesta()
    {
        _conversaciones.FallaReservaAcuse = true;
        var registro = new RegistroExportacionFalso();

        var envio = () => Servicio(registro).EnviarAsync([Pendiente()], CancellationToken.None);

        await envio.Should().NotThrowAsync();
        _graph.VecesEnviado.Should().Be(0);
        registro.Filas.Should().BeEmpty();
        _descarte.VecesDescartado.Should().Be(1);
    }

    [Fact]
    public async Task Un_envio_fallido_gasta_la_reserva_porque_Graph_pudo_aceptarlo()
    {
        _graph.FallaEnvio = true;
        await Servicio().EnviarAsync([Pendiente()], CancellationToken.None);

        _graph.FallaEnvio = false;
        await Servicio().EnviarAsync([Pendiente("msg-2", "hilo-2")], CancellationToken.None);

        _graph.VecesEnviado.Should().Be(1, "cuenta los intentos: solo el fallido llegó a Graph");
    }

    [Fact]
    public async Task Dos_conversaciones_nuevas_del_mismo_remitente_en_un_lote_llevan_un_acuse()
    {
        await Servicio().EnviarAsync(
            [Pendiente(), Pendiente("msg-2", "hilo-2")], CancellationToken.None);

        _graph.VecesEnviado.Should().Be(1);
    }

    [Theory]
    [InlineData(nameof(RegistroExportacionFalso.Falla))]
    [InlineData(nameof(Microsoft365GraphClientFalso.FallaEnvio))]
    [InlineData(nameof(Microsoft365GraphClientFalso.FallaRefresco))]
    public async Task Ningun_registro_lleva_la_direccion_ni_el_asunto_ni_el_cuerpo(string fallo)
    {
        _graph.FallaEnvio = fallo == nameof(Microsoft365GraphClientFalso.FallaEnvio);
        _graph.FallaRefresco = fallo == nameof(Microsoft365GraphClientFalso.FallaRefresco);
        var registro = new RegistroExportacionFalso { Falla = fallo == nameof(RegistroExportacionFalso.Falla) };

        await Servicio(registro).EnviarAsync([Pendiente()], CancellationToken.None);

        _log.Entradas.Should().NotBeEmpty();
        _log.Entradas.Should().AllSatisfy(e =>
        {
            e.Texto.Should().NotContain(Destinatario);
            e.Texto.Should().NotContain("Asunto del correo");
            e.Texto.Should().NotContain("Cuerpo del correo");
            e.Texto.Should().NotContain("Registro no disponible");
        });
    }

    [Fact]
    public void La_plantilla_es_fija_y_no_lleva_huecos_ni_datos_del_correo()
    {
        PlantillaAcuseBuzon.EsBorrador.Should().BeTrue("Chris no ha aprobado el texto definitivo");
        PlantillaAcuseBuzon.CuerpoHtml.Should().NotContainAny("{", "}", "@");
    }
}
