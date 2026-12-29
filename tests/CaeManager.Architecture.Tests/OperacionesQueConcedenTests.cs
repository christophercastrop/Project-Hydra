using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using CaeManager.Application.Asignaciones;
using CaeManager.Application.Centros.Commands.CrearCentro;
using CaeManager.Application.Centros.Commands.EditarCentro;
using CaeManager.Application.Centros.Commands.EliminarCentro;
using CaeManager.Application.Centros.Commands.EliminarCentros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Todo uso de la transacción sin recuperación está clasificado. Una operación que da algo que otra persona puede retirar
/// (rol, cuenta, cartera, responsabilidad, delegación, permiso) va con <see cref="ConcesionConRecuperacion"/> o con
/// <see cref="ITransaccionDeComando.EjecutarConRecuperacionAsync"/>. Aquí solo caben las que no dan nada, y las que lo dan
/// pero comprueban dentro de la operación que nadie lo ha cambiado desde entonces: su motivo dice cómo.
///
/// Cada entrada es el tipo completo, el método y el número de llamadas: una operación nueva en una clase ya clasificada
/// también hay que mirarla. Lee el IL, no el texto: ve el método al que se llama, también dentro de lambdas y métodos
/// asíncronos.
/// </summary>
public class OperacionesQueConcedenTests
{
    private const BindingFlags Todo = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private static readonly string[] Envolturas =
    [
        "CaeManager.Application.Asignaciones.ISerializacionAsignaciones.EjecutarConRecuperacionAsync",
        "CaeManager.Application.Documentos.Acreditacion.ISerializacionAltasAcreditacionEmpresa.EjecutarConcesionAsync",
        "CaeManager.Application.Empresas.ILimiteEmpresaPropia.SerializarConRecuperacionAsync",
        "CaeManager.Application.Empresas.LimiteEmpresaPropia.SerializarAsync",
        "CaeManager.Application.Empresas.LimiteEmpresaPropia.SerializarConRecuperacionAsync",
        "CaeManager.Infrastructure.Exportacion.CandadoExportacionCompleta.EjecutarAsync x3",
        "CaeManager.Infrastructure.Inbound.Persistence.BloqueoAsignacionTrabajadorContratoEnBase.EjecutarAsync x2",
        "CaeManager.Infrastructure.Inbound.Persistence.BloqueoAsignacionTrabajadorContratoEnBase.EjecutarConAsignacionBloqueadaAsync",
        "CaeManager.Infrastructure.Inbound.Persistence.BloqueoAsignacionTrabajadorContratoEnBase.EjecutarConLecturaReservadaAsync",
        "CaeManager.Infrastructure.Inbound.Persistence.BloqueoEmpresaContratistaDelAtajoEnBase.EjecutarConEmpresaBloqueadaAsync x3",
        "CaeManager.Infrastructure.Inbound.Persistence.SerializacionFechasDocumentoOriginal.EjecutarAsync",
        "CaeManager.Infrastructure.Inbound.Persistence.UsoCifEmpresaContratistaEnBase.EjecutarConContratosBloqueadosAsync x3",
        "CaeManager.Infrastructure.Persistence.CaeManagerDbContext.ConVigenciaDeCentrosAsync",
        "CaeManager.Infrastructure.Persistence.CandadoEmpresaPropia.EjecutarAsync x3",
        "CaeManager.Infrastructure.Persistence.CandadoEmpresaPropia.EjecutarConRecuperacionAsync",
        "CaeManager.Infrastructure.Persistence.SerializacionAltasAcreditacionEmpresa.EjecutarAsync x4",
        "CaeManager.Infrastructure.Persistence.SerializacionAltasAcreditacionEmpresa.EjecutarConcesionAsync",
        "CaeManager.Infrastructure.Persistence.SerializacionAltasAcreditacionEmpresa.EjecutarConRecuperacionAsync",
    ];

    private static readonly Dictionary<string, string> Clasificados = new (string Motivo, string[] Usos)[]
    {
        ("Candado o envoltura: ejecuta lo que le pasan, y también se clasifica a quien lo llama.", Envolturas),
        ("Usa la recuperación a través de su candado: lo confirmado no se repite.",
        [
            "CaeManager.Application.Centros.Commands.CrearCentro.CrearCentroCommandHandler.Handle",
            "CaeManager.Application.Centros.Commands.EliminarCentro.EliminarCentroCommandHandler.Handle",
            "CaeManager.Application.Centros.Commands.EliminarCentros.EliminarCentrosCommandHandler.Handle",
        ]),
        ("Da algo, pero solo mientras la solicitud o el elemento sigue en el estado que la operación cambia, y lo lee dentro.",
        [
            "CaeManager.Application.Cumplimiento.Subencargados.ActivarSubencargadoCommandHandler.Handle",
            "CaeManager.Application.Operaciones.ApoyoCartera.Commands.AceptarPropuestaApoyoCarteraCommandHandler.Handle",
            "CaeManager.Application.Operaciones.IncorporacionCartera.Commands.AceptarSolicitudIncorporacionCarteraCommandHandler.Handle",
            "CaeManager.Application.Operaciones.IncorporacionCartera.Commands.RevocarIncorporacionCarteraCommandHandler.Handle",
        ]),
        ("Da algo, pero dentro compara la versión o el valor que vio quien lo pidió.",
        [
            "CaeManager.Application.Comercial.Commands.RegistrarSuscripcionTenant.RegistrarSuscripcionTenantCommandHandler.Handle",
            "CaeManager.Application.Comunicaciones.Commands.AsignarClienteConversacion.AsignarClienteConversacionCommandHandler.Handle",
            "CaeManager.Application.Inbound.ContratosAcceso.Commands.ActualizarContratoAcceso.ActualizarContratoAccesoCommandHandler.Handle",
            "CaeManager.Application.Inbound.ContratosAcceso.Commands.CambiarSuspensionContratoAcceso.CambiarSuspensionContratoAccesoCommandHandler.Handle",
            "CaeManager.Application.Inbound.ContratosAcceso.Commands.EditarNoAplicaRequisito.EditarNoAplicaRequisitoCommandHandler.Handle",
            "CaeManager.Application.Inbound.ContratosAcceso.Commands.FijarCondicionesContratoAcceso.FijarCondicionesContratoAccesoCommandHandler.Handle",
            "CaeManager.Application.Inbound.ContratosAcceso.Commands.RenovarContratoAcceso.RenovarContratoAccesoCommandHandler.Handle",
            "CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista.VincularComoEnContratoCommandHandler.Handle",
            "CaeManager.Application.Inbound.ContratosAcceso.Informes.AplicarEdicionGeneralCommandHandler.Handle",
            "CaeManager.Application.Inbound.Requisitos.Commands.AjustesContrato.CambiarAjusteRequisitoContratoCommandHandler.Handle",
        ]),
        ("Reactiva solo si nada posterior a la orden lo impide: una suspensión sellada después, o una baja ajena o fuera de plazo.",
        [
            "CaeManager.Application.Asignaciones.Commands.ReactivarAsignacion.ReactivarAsignacionCommandHandler.Handle",
            "CaeManager.Application.Tenants.Commands.ReactivarTenant.ReactivarTenantCommandHandler.Handle",
        ]),
        ("Crea un Tenant, una Asignación o un «No aplica» con el Id calculado fuera, o que se solapa consigo mismo: repetir choca con lo ya guardado.",
        [
            "CaeManager.Application.Asignaciones.Commands.CrearAsignacion.CrearAsignacionCommandHandler.Handle",
            "CaeManager.Application.Asignaciones.Commands.CrearAsignaciones.CrearAsignacionesCommandHandler.Handle",
            "CaeManager.Application.Inbound.ContratosAcceso.Commands.MarcarNoAplicaRequisito.MarcarNoAplicaRequisitoCommandHandler.Handle",
            "CaeManager.Application.Tenants.Commands.CrearClienteDelegante.CrearClienteDeleganteCommandHandler.Handle",
            "CaeManager.Application.Tenants.Commands.CrearOperadorCaeExterno.CrearOperadorCaeExternoCommandHandler.CrearRaizAsync",
            "CaeManager.Application.Tenants.Commands.CrearTenantPropietarioDeOperadorCaeExterno.CrearTenantPropietarioDeOperadorCaeExternoCommandHandler.Handle",
        ]),
        ("Marca que no se puede quitar: no hay retirada posterior que deshacer.",
        [
            "CaeManager.Application.Tenants.Commands.MarcarParticipanteTec.MarcarTenantComoParticipanteTecCommandHandler.Handle",
        ]),
        ("Relee el estado en el proveedor de pago: lo que escribe es lo vigente, no lo que se pidió.",
        [
            "CaeManager.Application.Comercial.Commands.ActualizarEstadoComercialTenant.ActualizarEstadoComercialTenantCommandHandler.Handle",
            "CaeManager.Application.Comercial.Common.ProcesadorWebhookSuscripcion.ProcesarAsync",
        ]),
        ("Solo retira, cierra, anula o elimina.",
        [
            "CaeManager.Application.Centros.Commands.EliminarDocumentacionRequeridaCentro.EliminarDocumentacionRequeridaCentroCommandHandler.Handle",
            "CaeManager.Application.Empresas.BajaDeEmpresa.EjecutarAsync",
            "CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RetirarTrabajadorContratoAcceso.RetirarTrabajadorContratoAccesoCommandHandler.Handle",
            "CaeManager.Application.Inbound.ContratosAcceso.Commands.ActividadesContrato.QuitarActividadContratoCommandHandler.Handle",
            "CaeManager.Application.Inbound.ContratosAcceso.Commands.AnularParticipacionContratoAcceso.AnularParticipacionContratoAccesoCommandHandler.Handle",
            "CaeManager.Application.Inbound.ContratosAcceso.Commands.CerrarContratoAcceso.CerrarContratoAccesoCommandHandler.Handle",
            "CaeManager.Application.Inbound.ContratosAcceso.Commands.RetirarParticipacionContratoAcceso.RetirarParticipacionContratoAccesoCommandHandler.Handle",
            "CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.DeshacerVeredictoInboundCommandHandler.Handle",
            "CaeManager.Application.Inbound.Requisitos.Commands.AjustesContrato.AcabarAjusteRequisitoContratoCommandHandler.Handle",
            "CaeManager.Application.Inbound.Requisitos.Commands.AjustesContrato.AnularAjusteRequisitoContratoCommandHandler.Handle",
            "CaeManager.Application.Operaciones.ApoyoCartera.Commands.TerminarApoyoCarteraCommandHandler.TerminarAsync",
            "CaeManager.Application.Tenants.Commands.DesactivarDelegacionTenant.DesactivarDelegacionTenantCommandHandler.Handle",
            "CaeManager.Application.Usuarios.Commands.EliminarUsuarioPendiente.EliminarUsuarioPendienteCommandHandler.Handle",
            "CaeManager.Infrastructure.Operaciones.ExpiracionAsignacionesHostedService.CerrarExpiradasAsync",
            "CaeManager.Infrastructure.Persistence.Repositories.CentroRepository.GuardarBajasAsync",
        ]),
        ("Escribe datos de negocio, no permisos.",
        [
            "CaeManager.Application.Centros.Commands.CrearCanalGestion.CrearCanalGestionCommandHandler.Handle",
            "CaeManager.Application.Centros.Commands.EditarCentro.EditarCentroCommandHandler.Handle",
            "CaeManager.Application.Centros.Commands.EstablecerDocumentacionRequeridaCentro.EstablecerDocumentacionRequeridaCentroCommandHandler.Handle",
            "CaeManager.Application.Centros.Commands.EstablecerGestionCaeCentro.EstablecerGestionCaeCentroCommandHandler.Handle",
            "CaeManager.Application.Clientes.Commands.CrearCliente.CrearClienteCommandHandler.Handle",
            "CaeManager.Application.Comunicaciones.Commands.VincularConversacion.VincularConversacionCommandHandler.Handle",
            "CaeManager.Application.Documentos.Commands.CrearDocumento.CrearDocumentoCommandHandler.Handle",
            "CaeManager.Application.Documentos.Commands.MarcarAcreditacionNoRequerida.MarcarAcreditacionNoRequeridaCommandHandler.Handle",
            "CaeManager.Application.Documentos.Commands.RenovarDocumento.RenovarDocumentoCommandHandler.RenovarConArchivoNuevoAsync",
            "CaeManager.Application.Empresas.AltaEmpresaPropiaDeTenant.GuardarAsync",
            "CaeManager.Application.Empresas.Commands.CrearEmpresa.CrearEmpresaCommandHandler.Handle",
            "CaeManager.Application.Empresas.DuplicadosEmpresa.EscribirConGuardaDeCifAsync",
            "CaeManager.Application.Importacion.Commands.EjecutarImportacion.EjecutarImportacionCommandHandler.ConstruirYConfirmarAsync x2",
            "CaeManager.Application.Importacion.Commands.EjecutarImportacionCombinada.EjecutarImportacionCombinadaCommandHandler.ConstruirYConfirmarAsync",
            "CaeManager.Application.Importacion.Commands.EjecutarImportacionCombinada.EjecutarImportacionCombinadaCommandHandler.Handle",
            "CaeManager.Application.Importacion.Commands.EjecutarImportacionMaestra.EjecutarImportacionMaestraCommandHandler.EjecutarAsync x2",
            "CaeManager.Application.Inbound.AccesoFisico.Registrar.RegistradorAcceso.RegistrarAsync",
            "CaeManager.Application.Inbound.AutorizacionesLectura.Commands.SubirDocumentoRequerimientoTec.SubirDocumentoRequerimientoTecCommandHandler.Handle x2",
            "CaeManager.Application.Inbound.CentrosPropios.CrearCentroPropioCommandHandler.Handle",
            "CaeManager.Application.Inbound.ConsentimientoLectura.Commands.ContinuarSinAutorizarLectura.ContinuarSinAutorizarLecturaCommandHandler.Handle",
            "CaeManager.Application.Inbound.ContratosAcceso.Riesgos.GestionarRiesgoContratoCommandHandler.Handle",
            "CaeManager.Application.Inbound.InformacionCentro.ConfigurarCuestionarioInduccionCommandHandler.Handle",
            "CaeManager.Application.Inbound.PerfilesTrabajador.Commands.DeclararPerfilTrabajador.DeclararPerfilTrabajadorCommandHandler.Handle",
            "CaeManager.Application.Plantillas.Commands.GenerarDocumentoIndividual.GenerarDocumentoIndividualCommandHandler.Handle",
            "CaeManager.Application.Plantillas.Commands.ProcesarItemLoteGeneracion.ProcesarItemLoteGeneracionCommandHandler.Handle",
            "CaeManager.Application.TiposDocumento.Commands.EditarTipoDocumento.EditarTipoDocumentoCommandHandler.Handle",
            "CaeManager.Application.Trabajadores.Commands.ResolverDeteccionAusente.ResolverDeteccionAusenteCommandHandler.Handle",
            "CaeManager.Application.Trabajadores.Commands.ResolverDeteccionNuevo.ResolverDeteccionNuevoCommandHandler.Handle",
            "CaeManager.Application.Vehiculos.Commands.CrearVehiculo.CrearVehiculoCommandHandler.Handle",
            "CaeManager.Application.Visitas.AltaDeVisita.AltaDeVisitaConAsignaciones.EjecutarAsync",
            "CaeManager.Application.Visitas.Commands.ReabrirExpedienteVisita.ReabrirExpedienteVisitaCommandHandler.Handle",
        ]),
        ("Recupera de la papelera algo que la portería no mira. Un Documento eliminado no quita la aptitud ya valorada: se calcula con la copia validada. El de Empresa vuelve a dejar pendientes sus acreditaciones, que no dan acceso.",
        [
            "CaeManager.Application.Documentos.Commands.RestaurarDocumento.RestaurarDocumentoCommandHandler.RestaurarAsync",
            "CaeManager.Application.Vehiculos.Commands.RestaurarVehiculo.RestaurarVehiculoCommandHandler.Handle",
        ]),
        ("Ejecuta otras operaciones dentro de la suya: cada paso se marca hecho en la misma transacción.",
        [
            "CaeManager.Application.AsistenteIa.Edicion.EjecutarPlanTareaAsistenteCommandHandler.EjecutarPasoAsync",
        ]),
        ("Registra lecturas, entradas, consumo de IA, envíos, avisos y exportaciones.",
        [
            "CaeManager.Application.Comunicaciones.Commands.GenerarRespuestaSugerida.GenerarRespuestaSugeridaCommandHandler.Handle",
            "CaeManager.Application.Comunicaciones.RegistroEnvioAceptado.IntentarAsync",
            "CaeManager.Application.Empresas.Queries.PaqueteDocumentalEmpresa.DescargarPaqueteEmpresaQueryHandler.Handle",
            "CaeManager.Application.Exportacion.SolicitarExportacionCompletaCommandHandler.Handle",
            "CaeManager.Application.HerramientasPdf.UnirPdfQueryHandler.RegistrarAperturasAsync",
            "CaeManager.Infrastructure.BandejaSalida.DespachadorBandejaSalida.ProcesarConSuscriptorAsync",
            "CaeManager.Infrastructure.Comunicaciones.ContextoOperativoConversacionService.AvisarCriticaAsync",
            "CaeManager.Infrastructure.Inbound.Persistence.RegistroAccesoRepository.GuardarAsync",
        ]),
        ("Su candado se une a la transacción con recuperación que ya abrió la misma operación.",
        [
            "CaeManager.Application.Centros.Commands.RestaurarCentro.RestaurarCentroCommandHandler.RestaurarAsync",
            "CaeManager.Application.Inbound.ContratosAcceso.Commands.InvitarAlAltaTec.InvitarAlAltaTecCommandHandler.GuardarBajoBloqueoAsync",
        ]),
        ("Siembra de datos de demostración.",
        [
            "CaeManager.Infrastructure.Persistence.Seed.InboundDemoSeeder.EnUnaTransaccionAsync",
            "CaeManager.Infrastructure.Persistence.Seed.InboundVolumenSeeder.EnUnaTransaccionAsync",
            "CaeManager.Infrastructure.Persistence.Seed.SiembraEmpresaPropia.DarDeAltaAsync",
        ]),
        ("Decide sobre un Documento: su candado no repite la operación una vez intentada, falla y se vuelve a mirar.",
        [
            "CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.CapturaSombraInbound.RegistrarAsync",
            "CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.DecidirRevalidacionInboundCommandHandler.ConOriginalAsync",
            "CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.RegistrarEvidenciaInboundCommandHandler.Handle",
            "CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.RegistrarVeredictoInboundCommandHandler.Handle",
            "CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.RegistrarVeredictoInboundCommandHandler.RegistrarLoteAsync",
            "CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.ValidarEvidenciaInboundCommandHandler.Handle",
        ]),
    }.SelectMany(g => g.Usos.Select(u => (u, g.Motivo))).ToDictionary(p => p.u, p => p.Motivo);

    [Fact]
    public void Todo_uso_de_la_transaccion_sin_recuperacion_esta_clasificado()
    {
        var usos = Usos(EsSinRecuperacion);
        string.Join(Environment.NewLine, usos.Except(Clasificados.Keys).Order()).Should().BeEmpty(
            "si la operación da un rol, una cuenta, una cartera, una responsabilidad, una delegación o un permiso, usa " +
            "EjecutarConcesionAsync; si no lo da, clasifícala aquí con su motivo");
        string.Join(Environment.NewLine, Clasificados.Keys.Except(usos).Order()).Should().BeEmpty("una entrada que ya no se usa dejaría pasar un uso futuro sin mirarlo");
    }

    // La clasificación cuenta llamadas al candado, pero las dos variantes tienen el mismo llamante.
    [Theory]
    [InlineData(typeof(CrearCentroCommandHandler), typeof(ILimiteEmpresaPropia), nameof(ILimiteEmpresaPropia.SerializarConRecuperacionAsync))]
    [InlineData(typeof(EditarCentroCommandHandler), typeof(ILimiteEmpresaPropia), nameof(ILimiteEmpresaPropia.SerializarConRecuperacionAsync))]
    [InlineData(typeof(EliminarCentroCommandHandler), typeof(ISerializacionAsignaciones), nameof(ISerializacionAsignaciones.EjecutarConRecuperacionAsync))]
    [InlineData(typeof(EliminarCentrosCommandHandler), typeof(ISerializacionAsignaciones), nameof(ISerializacionAsignaciones.EjecutarConRecuperacionAsync))]
    public void Las_escrituras_de_Centros_usan_una_sola_vez_la_variante_con_recuperacion(Type manejador, Type candado, string variante)
    {
        var llamadas = manejador.GetNestedTypes(Todo).Prepend(manejador)
            .SelectMany(tipo => tipo.GetMethods(Todo).Where(m => MetodoEscrito(tipo, m) == "Handle"))
            .SelectMany(Llamadas)
            .Where(m => m.DeclaringType == candado && EsEnvoltura(m))
            .Select(m => m.Name);

        llamadas.Should().Equal(variante);
    }

    /// <summary>Control: el lector de IL ve las concesiones. Si dejara de verlas, la prueba de arriba pasaría en vacío.</summary>
    [Fact]
    public void Las_operaciones_que_conceden_usan_la_transaccion_con_recuperacion()
    {
        Usos(EsConRecuperacion).Should().Contain(
        [
            "CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador.DecidirAsignacionTrabajadorCommandHandler.Handle",
            "CaeManager.Application.Retencion.EjecucionPurgaService.EjecutarAsync",
            "CaeManager.Application.Documentos.Acreditacion.HistorialDeAcreditacionBehavior`2.Handle",
            "CaeManager.Application.Inbound.TrabajadoresContratistas.Commands.AutoridadEscrituraTrabajadorContratista.EscribirAsync",
            "CaeManager.Application.Centros.Commands.RestaurarCentro.RestaurarCentroCommandHandler.Handle",
            "CaeManager.Application.Clientes.Commands.ReasignarEjecutivoCliente.ReasignarEjecutivoClienteCommandHandler.Handle",
            "CaeManager.Application.Clientes.Commands.RestaurarCliente.RestaurarClienteCommandHandler.Handle",
            "CaeManager.Application.Comunicaciones.Commands.AsignarEjecutivoConversacion.AsignarEjecutivoConversacionCommandHandler.Handle",
            "CaeManager.Application.Configuracion.Commands.ActualizarSeguridadAcceso.ActualizarSeguridadAccesoCommandHandler.Handle",
            "CaeManager.Application.Empresas.Commands.RestaurarEmpresa.RestaurarEmpresaCommandHandler.Handle",
            "CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DecidirTenantTce.DecidirTenantTceCommandHandler.Handle",
            "CaeManager.Application.Inbound.ControlAcceso.Commands.AsignarCentrosControlAcceso.AsignarCentrosControlAccesoCommandHandler.Handle",
            "CaeManager.Application.Integraciones.Commands.FijarResponsableBuzon.FijarResponsableBuzonCommandHandler.Handle",
            "CaeManager.Application.Subcontratas.Commands.RestaurarSubcontrata.RestaurarSubcontrataCommandHandler.Handle",
            "CaeManager.Application.Tenants.Commands.CrearDelegacionTenant.CrearDelegacionTenantCommandHandler.Handle",
            "CaeManager.Application.Tenants.Commands.ReactivarDelegacionTenant.ReactivarDelegacionTenantCommandHandler.Handle",
            "CaeManager.Application.Trabajadores.Commands.RestaurarTrabajador.RestaurarTrabajadorCommandHandler.Handle",
            "CaeManager.Application.Usuarios.Commands.AsignarCarteraGestorCae.AsignarCarteraGestorCaeCommandHandler.Handle",
            "CaeManager.Application.Usuarios.Commands.AsignarCarteraGestorCae.ResponsabilidadInboundGestorCae.EscribirAsync",
            "CaeManager.Application.Usuarios.Commands.AsignarRolACuenta.AsignarRolACuentaCommandHandler.Handle",
            "CaeManager.Application.Usuarios.Commands.AsumirPrincipalDeOperacion.AsumirPrincipalDeOperacionCommandHandler.Handle",
            "CaeManager.Application.Usuarios.Commands.CambiarActivacionUsuario.CambiarActivacionUsuarioCommandHandler.Handle",
            "CaeManager.Application.Usuarios.Commands.CrearUsuario.CrearUsuarioCommandHandler.Handle",
            "CaeManager.Application.Usuarios.Commands.DesignarGestorCaePrincipal.DesignarGestorCaePrincipalCommandHandler.Handle",
            "CaeManager.Application.Usuarios.Commands.EditarUsuario.EditarUsuarioCommandHandler.Handle",
            "CaeManager.Infrastructure.Identity.SegundoFactorDeCuentasIdentity.RestablecerPorSesionPrivilegiadaAsync",
            "CaeManager.Infrastructure.Plataforma.AjusteSegundoFactorPorPlataforma.CambiarAsync",
            "CaeManager.Infrastructure.Plataforma.ConcesionAdministradorPorPlataforma.ConcederAsync",
        ]);
    }

    private static bool EsTransaccion(MethodBase metodo) =>
        metodo.DeclaringType == typeof(ITransaccionDeComando) || metodo.DeclaringType == typeof(TransaccionDeComando);

    /// <summary>
    /// Las envolturas abren la transacción por quien las llama, así que también cuentan sus llamantes. Las interfaces se
    /// deducen de las clases clasificadas como envoltura: una nueva entra sola al clasificarla. Las del DbContext no, porque
    /// también son las de todas las lecturas: de él cuentan sus propios métodos.
    /// </summary>
    private static readonly HashSet<Type> InterfacesDeEnvoltura = [.. Tipos()
        .Where(t => t is { IsClass: true, FullName: not null } && t != typeof(CaeManagerDbContext) && Envolturas.Any(e => e.StartsWith(t.FullName + ".", StringComparison.Ordinal)))
        .SelectMany(t => t.GetInterfaces())
        .Where(i => i.Namespace?.StartsWith("CaeManager.", StringComparison.Ordinal) == true)];

    private static bool EsEnvoltura(MethodBase metodo) =>
        metodo.DeclaringType is { } tipo
        && (tipo == typeof(CaeManagerDbContext) || InterfacesDeEnvoltura.Contains(tipo) || tipo.GetInterfaces().Any(InterfacesDeEnvoltura.Contains))
        && metodo.GetParameters().Any(p => typeof(Delegate).IsAssignableFrom(p.ParameterType));

    private static bool EsSinRecuperacion(MethodBase metodo) =>
        metodo.Name == nameof(ITransaccionDeComando.EjecutarAsync) && EsTransaccion(metodo)
        || metodo.Name != Concesion && EsEnvoltura(metodo);

    private const string Concesion = nameof(ConcesionConRecuperacion.EjecutarConcesionAsync);

    private static bool EsConRecuperacion(MethodBase metodo) =>
        metodo.DeclaringType == typeof(ConcesionConRecuperacion) && metodo.Name == Concesion
        || EsTransaccion(metodo) && metodo.Name == nameof(ITransaccionDeComando.EjecutarConRecuperacionAsync)
        || metodo.Name == Concesion && EsEnvoltura(metodo);

    private static IEnumerable<Type> Tipos() =>
        new[] { typeof(ITransaccionDeComando).Assembly, typeof(TransaccionDeComando).Assembly, typeof(Program).Assembly }
            .SelectMany(e => e.GetTypes());

    /// <summary>Tipo completo, método y, si hay más de una, número de llamadas.</summary>
    private static HashSet<string> Usos(Func<MethodBase, bool> buscado)
    {
        var usos = new Dictionary<string, int>();
        foreach (var tipo in Tipos())
        {
            var dueno = tipo;
            while (dueno.DeclaringType is { } contenedor)
                dueno = contenedor;
            // La propia transacción y sus envolturas se llaman a sí mismas.
            if (dueno == typeof(ITransaccionDeComando) || dueno == typeof(TransaccionDeComando) || dueno == typeof(ConcesionConRecuperacion))
                continue;

            foreach (var metodo in tipo.GetMethods(Todo).Cast<MethodBase>().Concat(tipo.GetConstructors(Todo)))
            {
                var llamadas = Llamadas(metodo).Count(buscado);
                if (llamadas == 0)
                    continue;
                var clave = $"{dueno.FullName}.{MetodoEscrito(tipo, metodo)}";
                usos[clave] = usos.GetValueOrDefault(clave) + llamadas;
            }
        }

        return [.. usos.Select(u => u.Value == 1 ? u.Key : $"{u.Key} x{u.Value}")];
    }

    /// <summary>Un método asíncrono o una lambda se compilan aparte, con el nombre del método entre ángulos.</summary>
    private static string MetodoEscrito(Type tipo, MethodBase metodo)
    {
        var generado = Regex.Match($"{metodo.Name} {tipo.Name}", @"<(\w+)>");
        return generado.Success ? generado.Groups[1].Value : metodo.Name;
    }

    private static readonly Dictionary<short, OpCode> Codigos = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(c => (OpCode)c.GetValue(null)!)
        .ToDictionary(c => c.Value);

    private static IEnumerable<MethodBase> Llamadas(MethodBase metodo)
    {
        var il = metodo.GetMethodBody()?.GetILAsByteArray() ?? [];
        var delTipo = metodo.DeclaringType is { IsGenericType: true } tipo ? tipo.GetGenericArguments() : null;
        var delMetodo = metodo.IsGenericMethod ? metodo.GetGenericArguments() : null;
        for (var i = 0; i < il.Length;)
        {
            short valor = il[i++];
            if (valor == 0xFE)
                valor = unchecked((short)(0xFE00 | il[i++]));
            var codigo = Codigos[valor];
            if (codigo.OperandType == OperandType.InlineMethod
                && metodo.Module.ResolveMethod(BitConverter.ToInt32(il, i), delTipo, delMetodo) is { } llamado)
                yield return llamado;

            i += codigo.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, i),
                _ => 4,
            };
        }
    }
}
