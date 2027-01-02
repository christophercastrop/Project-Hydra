using System.Reflection;
using System.Runtime.CompilerServices;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.PerfilesTrabajador;
using CaeManager.Application.Inbound.PerfilesTrabajador.Commands.DeclararPerfilTrabajador;
using CaeManager.Application.Inbound.ReglasAviso;
using CaeManager.Domain.Common;
using FluentAssertions;
using MediatR;
using Xunit;

namespace CaeManager.Application.Tests.Inbound;

/// <summary>
/// Cada handler de Inbound pide su capacidad <b>antes de tocar nada</b> y, si se le niega, responde la denegación sin
/// ningún efecto (B-03; Codex, ronda 1: el doble permisivo de los tests de cada handler y el grafo de IL no ven que un
/// handler ignore el booleano). Se construye cada handler con una puerta que niega y anota la capacidad pedida, y
/// los avisos internos habilitados y <c>null</c> en las demás dependencias. Se activa la opción de gestión de la consulta
/// comercial y las demás peticiones se dejan sin inicializar. Si el handler consultara los datos, la cartera o el usuario
/// antes de la puerta, fallaría con una excepción. La tabla fija qué capacidad pide cada
/// uno, así que pedir otra (una escritura con LeerInbound, una validación con Gestionar) también pone esto en rojo.
/// </summary>
public class HandlersInboundDeniegaSinCapacidadTests
{
    private const string Espacio = "CaeManager.Application.Inbound.";

    /// <summary>La capacidad que pide cada handler (sin el prefijo <see cref="Espacio"/>).</summary>
    private static readonly Dictionary<string, CapacidadInbound> Esperada = new()
    {
        ["AccesoFisico.Bitacora.ObtenerBitacoraIngresosQueryHandler"] = CapacidadInbound.LeerInbound,
        ["AccesoFisico.Comprobar.ComprobarCredencialQueryHandler"] = CapacidadInbound.ControlarAcceso,
        ["AccesoFisico.Presentes.ObtenerConciliacionAccesoQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["AccesoFisico.Presentes.ConfigurarMatrizConcurrenciaCentroCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["AccesoFisico.Presentes.GestionarSucesoCentroCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["AccesoFisico.Presentes.ObtenerSolicitudesPermisoTrabajoQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["AccesoFisico.Presentes.ObtenerSucesosCentroQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["AccesoFisico.Presentes.PlanificarCentroCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["AccesoFisico.Presentes.ObtenerConcurrenciaCentroQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["AccesoFisico.Presentes.ObtenerPlanificacionCentroQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["AccesoFisico.Presentes.ObtenerReglaDocumentalPermisoQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["AccesoFisico.Presentes.ObtenerPreviaPermisoTrabajoQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["AccesoFisico.Presentes.ObtenerListaEvacuacionDelCentroQueryHandler"] = CapacidadInbound.LeerInbound,
        ["AccesoFisico.Presentes.ObtenerListaEvacuacionEnPorteriaQueryHandler"] = CapacidadInbound.ControlarAcceso,
        ["AccesoFisico.Presentes.ObtenerPresentesAhoraDelCentroQueryHandler"] = CapacidadInbound.LeerInbound,
        ["AccesoFisico.Presentes.ObtenerPresentesAhoraEnPorteriaQueryHandler"] = CapacidadInbound.ControlarAcceso,
        ["AccesoFisico.Informes.ObtenerInformePermanenciaQueryHandler"] = CapacidadInbound.LeerInbound,
        ["AccesoFisico.Credenciales.EmitirCredencialCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["AccesoFisico.Credenciales.RegenerarCredencialCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["AccesoFisico.Credenciales.RevocarCredencialCommandHandler"] = CapacidadInbound.GestionarInbound,
        // Pide primero LeerInbound y, solo si la tiene, GestionarInbound (PuedeGestionar) y ValidarInbound (proyección).
        ["AccesoFisico.Credenciales.ObtenerCredencialesContratoAccesoQueryHandler"] = CapacidadInbound.LeerInbound,
        ["AccesoFisico.IngresosTec.ObtenerIngresosTecQueryHandler"] = CapacidadInbound.ParticipanteTec,
        ["AccesoFisico.PlantillasCredencial.CrearOActualizarPlantillaCredencialCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["AccesoFisico.PlantillasCredencial.ObtenerPlantillaCredencialQueryHandler"] = CapacidadInbound.LeerInbound,
        ["AccesoFisico.Registrar.RegistrarEntradaCommandHandler"] = CapacidadInbound.ControlarAcceso,
        ["AccesoFisico.Registrar.RegistrarSalidaCommandHandler"] = CapacidadInbound.ControlarAcceso,
        ["AccesoFisico.Registrar.RegistrarSalidaManualCommandHandler"] = CapacidadInbound.ControlarAcceso,
        ["Comercial.Queries.LineaInboundVigente.LineaInboundVigenteQueryHandler"] = CapacidadInbound.GestionarInbound,
        // Configuración de Inbound del Tenant TCE (IN-40b): gobierno, solo el Administrador en su propio Tenant.
        ["ConfiguracionTenant.CambiarAltaSubcontratacionCommandHandler"] = CapacidadInbound.GobernarInbound,
        ["ConfiguracionTenant.CambiarPlazoRegistrosAccesoCommandHandler"] = CapacidadInbound.GobernarInbound,
        ["ConfiguracionTenant.CambiarInterruptorCadenaInboundCommandHandler"] = CapacidadInbound.GobernarInbound,
        ["ConfiguracionTenant.ObtenerConfiguracionInboundQueryHandler"] = CapacidadInbound.GobernarInbound,
        ["ConfiguracionCentro.ObtenerPreparacionCentroQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["TrabajadoresContratistas.Queries.ObtenerTrabajadoresContratistas.ObtenerTrabajadoresContratistasQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["TrabajadoresContratistas.Commands.DarDeAltaTrabajadorContratistaCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["TrabajadoresContratistas.Commands.CorregirTrabajadorContratistaCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["Trabajadores.ImportarTrabajadoresTecCommandHandler"] = CapacidadInbound.ParticipanteTec,
        ["PerfilesTrabajador.Commands.DeclararPerfilTrabajador.DeclararPerfilTrabajadorCommandHandler"] = CapacidadInbound.ParticipanteTec,
        ["FormulariosCentro.SubirFormularioCentroTecCommandHandler"] = CapacidadInbound.ParticipanteTec,
        ["FormulariosCentro.GenerarFormularioCentroTecCommandHandler"] = CapacidadInbound.ParticipanteTec,
        ["AutorizacionesLectura.Commands.SubirDocumentoRequerimientoTec.SubirDocumentoRequerimientoTecCommandHandler"] = CapacidadInbound.ParticipanteTec,
        ["AutorizacionesLectura.Queries.ObtenerAutorizacionesLectura.ObtenerAutorizacionesLecturaQueryHandler"] = CapacidadInbound.ParticipanteTec,
        ["AutorizacionesLectura.Queries.TieneAutorizacionLecturaConcedida.TieneAutorizacionLecturaConcedidaQueryHandler"] = CapacidadInbound.ParticipanteTec,
        ["AutorizacionesLectura.Queries.ObtenerRequerimientosTec.ObtenerRequerimientosTecQueryHandler"] = CapacidadInbound.ParticipanteTec,
        ["AutorizacionesLectura.Queries.ObtenerRequerimientosTec.ObtenerHistorialDocumentalTecQueryHandler"] = CapacidadInbound.ParticipanteTec,
        ["AutorizacionesLectura.Queries.ObtenerRequerimientosTec.ObtenerPlanDocumentalTecQueryHandler"] = CapacidadInbound.ParticipanteTec,
        ["ConsentimientoLectura.Commands.AsignarTrabajadorContratoAcceso.AsignarTrabajadorContratoAccesoCommandHandler"] = CapacidadInbound.ParticipanteTec,
        ["ConsentimientoLectura.Commands.AsignarTrabajadoresContratoAcceso.AsignarTrabajadoresContratoAccesoCommandHandler"] = CapacidadInbound.ParticipanteTec,
        ["ConsentimientoLectura.Commands.ContinuarSinAutorizarLectura.ContinuarSinAutorizarLecturaCommandHandler"] = CapacidadInbound.ParticipanteTec,
        ["ConsentimientoLectura.Commands.DarConsentimientoLectura.DarConsentimientoLecturaCommandHandler"] = CapacidadInbound.ParticipanteTec,
        ["ConsentimientoLectura.Commands.DecidirContratoAccesoTec.DecidirContratoAccesoTecCommandHandler"] = CapacidadInbound.ParticipanteTec,
        ["ConsentimientoLectura.Commands.DecidirTenantTce.DecidirTenantTceCommandHandler"] = CapacidadInbound.ParticipanteTec,
        ["ConsentimientoLectura.Commands.RetirarTrabajadorContratoAcceso.RetirarTrabajadorContratoAccesoCommandHandler"] = CapacidadInbound.ParticipanteTec,
        ["ConsentimientoLectura.Commands.RestablecerLecturaTenantTce.RestablecerLecturaTenantTceCommandHandler"] = CapacidadInbound.ParticipanteTec,
        ["ConsentimientoLectura.Commands.RevocarConsentimientoLectura.RevocarConsentimientoLecturaCommandHandler"] = CapacidadInbound.ParticipanteTec,
        ["ConsentimientoLectura.Commands.RevocarLecturaTenantTce.RevocarLecturaTenantTceCommandHandler"] = CapacidadInbound.ParticipanteTec,
        ["ConsentimientoLectura.GestionarPropuestaSubcontratacionTecCommandHandler"] = CapacidadInbound.ParticipanteTec,
        ["ConsentimientoLectura.ObtenerPropuestasSubcontratacionTecQueryHandler"] = CapacidadInbound.ParticipanteTec,
        ["ConsentimientoLectura.Queries.ObtenerAsignacionesContratoTec.ObtenerAsignacionesContratoTecQueryHandler"] = CapacidadInbound.ParticipanteTec,
        ["ConsentimientoLectura.Queries.ObtenerAvisosContratoNuevo.ObtenerAvisosContratoNuevoQueryHandler"] = CapacidadInbound.ParticipanteTec,
        ["ConsentimientoLectura.Queries.ObtenerPrimerAccesoTec.ObtenerPrimerAccesoTecQueryHandler"] = CapacidadInbound.ParticipanteTec,
        ["ConsentimientoLectura.Queries.ObtenerQuienLee.ObtenerQuienLeeQueryHandler"] = CapacidadInbound.ParticipanteTec,
        ["ConsentimientoLectura.Queries.TieneContratoAccesoVinculado.TieneContratoAccesoVinculadoQueryHandler"] = CapacidadInbound.ParticipanteTec,
        ["CredencialesAcceso.Queries.ObtenerCarnesTec.ObtenerCarnesTecQueryHandler"] = CapacidadInbound.ParticipanteTec,
        // B-29: el Tenant TCE publica (Gestionar) y lee (Leer) su Información del Centro; el Tenant TEC la lista, la acusa y la
        // descarga (ParticipanteTec, y además Administrador).
        ["FormulariosCentro.PublicarFormularioCentroCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["FormulariosCentro.RetirarFormularioCentroCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["InformacionCentro.ConfigurarCuestionarioInduccionCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["InformacionCentro.ObtenerCuestionarioInduccionQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["InformacionCentro.PublicarInformacionCentroCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["InformacionCentro.PublicarVersionInformacionCentroCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["InformacionCentro.ObtenerInformacionCentroQueryHandler"] = CapacidadInbound.LeerInbound,
        ["InformacionCentro.ObtenerCentrosParaGestionInboundQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["InformacionCentro.ObtenerCentrosParaPublicarInformacionQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["InformacionCentro.ObtenerInformacionCentroTecQueryHandler"] = CapacidadInbound.ParticipanteTec,
        ["InformacionCentro.AcusarInformacionCentroCommandHandler"] = CapacidadInbound.ParticipanteTec,
        ["FormulariosCentro.DescargarCopiaFormularioCentroTecQueryHandler"] = CapacidadInbound.ParticipanteTec,
        ["FormulariosCentro.ObtenerCopiasFormularioCentroTecQueryHandler"] = CapacidadInbound.ParticipanteTec,
        ["FormulariosCentro.DescargarFormularioCentroTecQueryHandler"] = CapacidadInbound.ParticipanteTec,
        ["InformacionCentro.DescargarInformacionCentroTecQueryHandler"] = CapacidadInbound.ParticipanteTec,
        ["ControlAcceso.Commands.AsignarCentrosControlAcceso.AsignarCentrosControlAccesoCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ControlAcceso.Queries.ObtenerCentrosDeControlAccesoDeUsuario.ObtenerCentrosDeControlAccesoDeUsuarioQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["ControlAcceso.Queries.ObtenerMisCentrosDeControlAcceso.ObtenerMisCentrosDeControlAccesoQueryHandler"] = CapacidadInbound.ControlarAcceso,
        ["ContratosAcceso.Alcance.ObtenerCoberturaPropiaInboundQueryHandler"] = CapacidadInbound.LeerInbound,
        ["ContratosAcceso.AptosHoy.ObtenerAptosHoyDelCentroQueryHandler"] = CapacidadInbound.LeerInbound,
        ["ContratosAcceso.AptosHoy.ContarAutorizacionesHoyQueryHandler"] = CapacidadInbound.LeerInbound,
        ["ContratosAcceso.AptosHoy.BuscarTrabajadoresConAccesoQueryHandler"] = CapacidadInbound.LeerInbound,
        ["ContratosAcceso.AptosHoy.PrepararImpresionAptosHoyQueryHandler"] = CapacidadInbound.ValidarInbound,
        ["ContratosAcceso.Cumplimiento.ObtenerCumplimientoInboundAFechaQueryHandler"] = CapacidadInbound.ValidarInbound,
        ["ContratosAcceso.Cumplimiento.PrepararExpedienteInspeccionInboundQueryHandler"] = CapacidadInbound.ValidarInbound,
        ["ContratosAcceso.Cumplimiento.PuedeConsultarHistorialContratoQueryHandler"] = CapacidadInbound.ValidarInbound,
        ["ContratosAcceso.Informes.ObtenerRendimientoTceQueryHandler"] = CapacidadInbound.ValidarInbound,
        ["ContratosAcceso.Informes.ObtenerInformeCumplimientoInboundQueryHandler"] = CapacidadInbound.ValidarInbound,
        ["ContratosAcceso.Informes.ObtenerPreviaAportacionAsistidaQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Informes.ObtenerPreviaDocumentalPagoQueryHandler"] = CapacidadInbound.ValidarInbound,
        ["ContratosAcceso.Informes.ObtenerColaTrabajoInboundQueryHandler"] = CapacidadInbound.ValidarInbound,
        ["ContratosAcceso.Informes.ObtenerInicioInboundQueryHandler"] = CapacidadInbound.LeerInbound,
        ["ContratosAcceso.Informes.ObtenerPrevisionAccesoInboundQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Informes.ObtenerAvisosVigenciaContratoQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Informes.ObtenerPrevisionRenovacionInboundQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Informes.ObtenerImpactoRequisitoInboundQueryHandler"] = CapacidadInbound.ValidarInbound,
        ["ContratosAcceso.Informes.ObtenerPreviaEdicionGeneralQueryHandler"] = CapacidadInbound.ValidarInbound,
        ["ContratosAcceso.Informes.AplicarEdicionGeneralCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Informes.ObtenerReclamacionRequisitosInboundQueryHandler"] = CapacidadInbound.ValidarInbound,
        ["ContratosAcceso.QueSeLePedira.ObtenerQueSeLePediraInboundQueryHandler"] = CapacidadInbound.LeerInbound,
        ["ContratosAcceso.Excepciones.GestionarExcepcionAccesoCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Excepciones.ObtenerExcepcionesAccesoQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Riesgos.GestionarRiesgoContratoCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Riesgos.ObtenerRiesgosContratoQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Commands.ActividadesContrato.AnadirActividadContratoCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Commands.ActividadesContrato.QuitarActividadContratoCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Commands.ActualizarContratoAcceso.ActualizarContratoAccesoCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Commands.AnadirParticipacionContratoAcceso.AnadirParticipacionContratoAccesoCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Commands.AnularParticipacionContratoAcceso.AnularParticipacionContratoAccesoCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Commands.CambiarSuspensionContratoAcceso.CambiarSuspensionContratoAccesoCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Commands.CancelarContratoAcceso.CancelarContratoAccesoCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Commands.CerrarContratoAcceso.CerrarContratoAccesoCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Commands.CrearContratoAcceso.CrearContratoAccesoCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Commands.CrearContratoAcceso.CrearContratosAccesoCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Commands.DarDeAltaEmpresaContratista.DarDeAltaEmpresaContratistaCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Commands.EditarNoAplicaRequisito.EditarNoAplicaRequisitoCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Commands.EliminarContratoAcceso.EliminarContratoAccesoCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Commands.FijarCondicionesContratoAcceso.FijarCondicionesContratoAccesoCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Commands.ImportarEmpresasContratistas.ImportarEmpresasContratistasCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Commands.MarcarNoAplicaRequisito.MarcarNoAplicaRequisitoCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Commands.RenovarContratoAcceso.RenovarContratoAccesoCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Commands.RetirarParticipacionContratoAcceso.RetirarParticipacionContratoAccesoCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Commands.VincularTenantContratista.VincularTenantContratistaCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Commands.InvitarAlAltaTec.InvitarAlAltaTecCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Queries.ObtenerEstadoInvitacionAltaTec.ObtenerEstadoInvitacionAltaTecQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["ReglasAviso.GuardarReglaAvisoInboundCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ReglasAviso.ObtenerAvisosInternosAlInicioQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["ReglasAviso.ObtenerReglasAvisoInboundQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Commands.DecidirAsignacionTrabajador.DecidirAsignacionTrabajadorCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Commands.VincularTenantContratista.VincularComoEnContratoCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Queries.ObtenerContratosReferenciaVinculo.ObtenerContratosReferenciaVinculoQueryHandler"] = CapacidadInbound.GestionarInbound,
        // Asignaciones confirmables: la lectura de la decisión, con la capacidad de la decisión.
        ["ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso.ObtenerAsignacionesContratoAccesoQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Queries.ContarAsignacionesPendientes.ContarAsignacionesPendientesQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.EvidenciasInbound.RegistrarEvidenciaInboundCommandHandler"] = CapacidadInbound.ValidarInbound,
        ["ContratosAcceso.EvidenciasInbound.ValidarEvidenciaInboundCommandHandler"] = CapacidadInbound.ValidarInbound,
        ["ContratosAcceso.EvidenciasInbound.RechazarEvidenciaInboundCommandHandler"] = CapacidadInbound.ValidarInbound,
        // B-22: el veredicto previo, su Deshacer y su materialización, con la capacidad del registro de la evidencia.
        ["ContratosAcceso.EvidenciasInbound.RegistrarVeredictoInboundCommandHandler"] = CapacidadInbound.ValidarInbound,
        ["ContratosAcceso.EvidenciasInbound.DecidirRevalidacionInboundCommandHandler"] = CapacidadInbound.ValidarInbound,
        ["ContratosAcceso.EvidenciasInbound.CerrarVeredictoInboundCommandHandler"] = CapacidadInbound.ValidarInbound,
        ["ContratosAcceso.EvidenciasInbound.DeshacerVeredictoInboundCommandHandler"] = CapacidadInbound.ValidarInbound,
        ["ContratosAcceso.EvidenciasInbound.MaterializarVeredictosInboundCommandHandler"] = CapacidadInbound.ValidarInbound,
        ["ContratosAcceso.EvidenciasInbound.ObtenerEstadoVeredictoInboundQueryHandler"] = CapacidadInbound.ValidarInbound,
        ["ContratosAcceso.EvidenciasInbound.ObtenerVeredictosSinAplicarInboundQueryHandler"] = CapacidadInbound.ValidarInbound,
        ["ContratosAcceso.EvidenciasInbound.ObtenerEvidenciasInboundQueryHandler"] = CapacidadInbound.LeerInbound,
        ["ContratosAcceso.EvidenciasInbound.ObtenerEvidenciaInboundPorIdQueryHandler"] = CapacidadInbound.LeerInbound,
        ["CentrosPropios.CrearCentroPropioCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["CentrosPropios.ObtenerCentrosPropiosQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.EvidenciasInbound.ObtenerCopiaCertificadoAptitudQueryHandler"] = CapacidadInbound.LeerInbound,
        ["ContratosAcceso.Queries.CentrosInbound.ObtenerCentroInboundPorIdQueryHandler"] = CapacidadInbound.LeerInbound,
        ["ContratosAcceso.Queries.CentrosInbound.ObtenerCentrosParaAltaContratoAccesoQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Queries.CotejarCifEmpresaContratista.CotejarCifEmpresaContratistaQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Queries.ObtenerColaValidacionInbound.ObtenerColaValidacionInboundQueryHandler"] = CapacidadInbound.ValidarInbound,
        ["ContratosAcceso.Queries.ObtenerColaValidacionInbound.ObtenerCriterioAceptacionInboundQueryHandler"] = CapacidadInbound.ValidarInbound,
        ["ContratosAcceso.Queries.ObtenerColaValidacionInbound.ObtenerDecisionesRevalidacionQueryHandler"] = CapacidadInbound.ValidarInbound,
        ["ContratosAcceso.Queries.ObtenerContratoAccesoPorId.ObtenerContratoAccesoPorIdQueryHandler"] = CapacidadInbound.LeerInbound,
        ["ContratosAcceso.Queries.ObtenerActividadContratosAcceso.ObtenerActividadContratosAccesoQueryHandler"] = CapacidadInbound.LeerInbound,
        ["ContratosAcceso.Queries.ObtenerContratosAcceso.ObtenerContratosAccesoQueryHandler"] = CapacidadInbound.LeerInbound,
        ["ContratosAcceso.Queries.ListadoEmpresasContratistas.ObtenerListadoEmpresasContratistasQueryHandler"] = CapacidadInbound.LeerInbound,
        ["ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso.ObtenerDatosDeFilasContratoAccesoQueryHandler"] = CapacidadInbound.LeerInbound,
        ["ContratosAcceso.Queries.ObtenerEmpresasContratistas.ObtenerEmpresasContratistasQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Queries.ObtenerRequisitosNoAplicaContrato.ObtenerRequisitosNoAplicaContratoQueryHandler"] = CapacidadInbound.LeerInbound,
        ["ContratosAcceso.Queries.ObtenerRespaldosNoAplicaContrato.ObtenerRespaldosNoAplicaContratoQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Queries.ObtenerTiposDocumentoParaIncluir.ObtenerTiposDocumentoParaIncluirQueryHandler"] = CapacidadInbound.GestionarInbound,
        ["ContratosAcceso.Queries.ObtenerLecturaInbound.ObtenerAutorizacionInboundQueryHandler"] = CapacidadInbound.LeerInbound,
        ["ContratosAcceso.Queries.ObtenerLecturaInbound.ObtenerDocumentosInboundQueryHandler"] = CapacidadInbound.LeerInbound,
        ["ContratosAcceso.Queries.ObtenerLecturaInbound.ObtenerArchivoInboundQueryHandler"] = CapacidadInbound.LeerInbound,
        // Pide primero ValidarInbound (la de la cola) y, solo si la tiene, LeerInbound: con la puerta que niega, solo la primera.
        ["ContratosAcceso.Queries.ObtenerLecturaInbound.ObtenerArchivoParaValidarInboundQueryHandler"] = CapacidadInbound.ValidarInbound,
        ["Requisitos.Commands.AjustesContrato.AcabarAjusteRequisitoContratoCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["Requisitos.Commands.AjustesContrato.AnularAjusteRequisitoContratoCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["Requisitos.Commands.AjustesContrato.CambiarAjusteRequisitoContratoCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["Requisitos.Commands.AjustesContrato.CrearAjusteRequisitoContratoCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["Requisitos.Commands.AnadirRequisitoAPlantilla.AnadirRequisitoAPlantillaCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["Requisitos.Commands.CrearEquivalenciaDocumental.CrearEquivalenciaDocumentalCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["Requisitos.Commands.CrearPlantillaRequisitos.CrearPlantillaRequisitosCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["Requisitos.Commands.CrearRequisitoPropio.CrearRequisitoPropioCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["Requisitos.Commands.EditarRequisitoPlantilla.EditarRequisitoPlantillaCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["Requisitos.Commands.RetirarEquivalenciaDocumental.RetirarEquivalenciaDocumentalCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["Requisitos.Commands.RetirarPlantillaRequisitos.RetirarPlantillaRequisitosCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["Requisitos.Commands.RetirarRequisitoPlantilla.RetirarRequisitoPlantillaCommandHandler"] = CapacidadInbound.GestionarInbound,
        ["Requisitos.Queries.BuscarRequisitosParecidosQueryHandler"] = CapacidadInbound.LeerInbound,
        ["Requisitos.Queries.ObtenerEquivalenciasDocumentalesQueryHandler"] = CapacidadInbound.LeerInbound,
        ["Requisitos.Queries.ObtenerPlantillaRequisitosPorIdQueryHandler"] = CapacidadInbound.LeerInbound,
        ["Requisitos.Queries.ObtenerPlantillasRequisitosQueryHandler"] = CapacidadInbound.LeerInbound,
    };

    /// <summary>Niega toda capacidad y anota cuáles se pidieron.</summary>
    private sealed class PuertaQueNiega : IAutorizacionInbound
    {
        public List<CapacidadInbound> Pedidas { get; } = [];

        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken)
        {
            Pedidas.Add(capacidad);
            return Task.FromResult(false);
        }
    }

    /// <summary>
    /// Auxiliares cuya denegación se comprueba en sus handlers o en pruebas propias.
    /// Las consultas directas que reciben la puerta se ejercitan en la prueba de inventario.
    /// </summary>
    private static readonly string[] AuxiliaresConPuerta =
    [
        // La construyen ComprobarCredencialQueryHandler, RegistrarEntradaCommandHandler y RegistrarSalidaCommandHandler.
        "AccesoFisico.Comprobar.ComprobadorCredencialEnCentro",
        // La apertura individual vuelve a comprobar ambas capacidades al bloquear el Documento original.
        "ContratosAcceso.EvidenciasInbound.CapturaSombraInbound",
        // Puerto del Núcleo: lo pide ObtenerEfectoBajaEmpresasQueryHandler, que no es de Inbound. Sin la capacidad no describe ninguno;
        // lo prueba ContratosDeAccesoDeEmpresaInboundTests.
        "ContratosAcceso.ContratosDeAccesoDeEmpresaInbound",
        // Los dos handlers de edición de la inducción revalidan la cartera y las capacidades del Tenant TCE.
        "InformacionCentro.AccesoInduccion",
    ];

    private static IEnumerable<Type> ClasesConPuerta() =>
        typeof(ICommand).Assembly.GetTypes().Where(t =>
            t is { IsClass: true, IsAbstract: false }
            && t.FullName!.StartsWith(Espacio, StringComparison.Ordinal)
            && t.GetConstructors().Any(c => c.GetParameters().Any(p => p.ParameterType == typeof(IAutorizacionInbound))));

    private static bool EsHandler(Type t) =>
        t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IRequestHandler<,>));

    private static IEnumerable<Type> HandlersConPuerta() => ClasesConPuerta().Where(EsHandler);

    public static TheoryData<string> Handlers()
    {
        var datos = new TheoryData<string>();
        foreach (var h in HandlersConPuerta()) datos.Add(h.FullName![Espacio.Length..]);
        return datos;
    }

    [Fact]
    public async Task El_permiso_de_declaracion_de_la_ficha_deniega_antes_de_consultar_el_rol_o_los_datos()
    {
        var puerta = new PuertaQueNiega();
        IPermisoDeclararPerfilTrabajador permiso = new DeclararPerfilTrabajadorCommandHandler(
            puerta, null!, null!, null!, null!, null!, null!, null!, null!, null!);

        var resultado = await permiso.ComprobarAsync(CancellationToken.None);

        puerta.Pedidas.Should().Equal(CapacidadInbound.ParticipanteTec);
        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
    }

    [Fact]
    public void La_tabla_cubre_exactamente_los_handlers_que_reciben_la_puerta()
    {
        HandlersConPuerta().Select(h => h.FullName![Espacio.Length..]).Should().BeEquivalentTo(Esperada.Keys,
            "un handler Inbound nuevo con la puerta entra en la tabla con su capacidad; uno que la pierde sale");
    }

    [Fact]
    public async Task Lo_que_recibe_la_puerta_sin_ser_handler_esta_inventariado()
    {
        var pendientes = ClasesConPuerta().Where(t => !EsHandler(t)).ToList();

        // La consulta del Perfil del Trabajador debe denegar antes de leer el contrato incluso con identificadores válidos.
        var puerta = new PuertaQueNiega();
        var consulta = new ConsultarPerfilParaRequisitos(puerta, null!, null!, null!, null!, null!, null!, null!);
        var perfil = await consulta.ConsultarAsync(Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None);

        puerta.Pedidas.Should().Equal(CapacidadInbound.LeerInbound);
        perfil.Should().BeNull();
        pendientes.Remove(consulta.GetType()).Should().BeTrue("la consulta debe seguir recibiendo la puerta");

        // Hay originales específicos. Ni la sesión ni el lector de contratos están disponibles antes de la puerta.
        var puertaTec = new PuertaQueNiega();
        var nombres = new NombresDestinatariosTec(puertaTec, null!, null!, null!, null!, null!, null!);
        var rotulos = await NombresDestinatariosDocumento.LeerAsync(nombres, hayEspecificos: true, CancellationToken.None);
        puertaTec.Pedidas.Should().Equal(CapacidadInbound.ParticipanteTec);
        rotulos.Should().BeSameAs(RotulosDestinatarios.SinNombres);
        pendientes.Remove(nombres.GetType()).Should().BeTrue("los nombres de destinatarios exigen la puerta del Tenant TEC");

        pendientes.Select(t => t.FullName![Espacio.Length..]).Should().BeEquivalentTo(
            AuxiliaresConPuerta, "cada clase nueva que recibe la puerta debe demostrar la denegación");
    }

    [Theory]
    [MemberData(nameof(Handlers))]
    public async Task Sin_la_capacidad_responde_la_denegacion_antes_de_tocar_nada(string nombre)
    {
        var tipo = typeof(ICommand).Assembly.GetType(Espacio + nombre)!;
        foreach (var interfaz in tipo.GetInterfaces().Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IRequestHandler<,>)))
            await ComprobarDenegacionAsync(nombre, tipo, interfaz);
    }

    private static async Task ComprobarDenegacionAsync(string nombre, Type tipo, Type interfaz)
    {
        var puerta = new PuertaQueNiega();
        var constructor = tipo.GetConstructors().Single();
        var argumentos = constructor.GetParameters()
            .Select(p => p.ParameterType == typeof(IAutorizacionInbound) ? (object)puerta
                : p.ParameterType == typeof(OpcionesAvisosInternosInbound) ? new OpcionesAvisosInternosInbound(true)
                // Encendida: apagada, la ventana del primer acceso no llega ni a preguntar por la capacidad.
                : p.ParameterType == typeof(DisponibilidadAutorizacionUnica) ? new DisponibilidadAutorizacionUnica("Development", () => "true", () => null) : null)
            .ToArray();
        var handler = constructor.Invoke(argumentos);

        var tipoPeticion = interfaz.GetGenericArguments()[0];
        var tipoRespuesta = interfaz.GetGenericArguments()[1];
        // La consulta comercial ordinaria solo comprueba la vigencia. Activamos la variante de gestión.
        var peticion = tipoPeticion == typeof(LineaInboundVigenteQuery)
            ? new LineaInboundVigenteQuery { ExigirGestion = true }
            : RuntimeHelpers.GetUninitializedObject(tipoPeticion);
        var handle = interfaz.GetMethod(nameof(IRequestHandler<IRequest<object>, object>.Handle))!;

        // Todo Handle devuelve Task<T>: se espera con dynamic para leer el resultado sin bloquear.
        object? respuesta = await (dynamic)handle.Invoke(handler, [peticion, CancellationToken.None])!;

        puerta.Pedidas.Should().Equal([Esperada[nombre]], "pide su capacidad, una vez, y ninguna otra");
        EsDenegacion(tipoRespuesta, respuesta).Should().BeTrue($"responde la denegación ({tipoRespuesta.Name})");
    }

    private static bool EsDenegacion(Type tipoRespuesta, object? respuesta)
    {
        if (respuesta is Result resultado)
            return resultado.EsFallido && resultado.Error.Codigo == AutorizacionInboundErrores.SinCapacidad.Codigo;
        if (respuesta is null)
            return true;
        // Query de interfaz que responde un booleano (p. ej. el gate del menú del Tenant TEC): la denegación es false.
        if (respuesta is bool permitido)
            return !permitido;
        if (respuesta is System.Collections.IEnumerable lista)
            return !lista.Cast<object>().Any();
        // La cobertura de la propia persona: no alcanza nada.
        if (respuesta is CoberturaDeAlcance cobertura)
            return cobertura == CoberturaDeAlcance.Ninguna;
        // La bitácora de ingresos envuelve su página con el recuento de entradas sin salida y las opciones de sus filtros:
        // todo a cero y sin opciones.
        if (respuesta is CaeManager.Application.Inbound.AccesoFisico.Bitacora.BitacoraIngresosDto bitacora)
            return bitacora.Ingresos.Elementos.Count == 0 && bitacora.Ingresos.TotalElementos == 0 && bitacora.EntradasSinSalida == 0
                && bitacora.Centros.Count == 0 && bitacora.EmpresasContratistas.Count == 0;
        // Los Centros propios: ninguno y sin ofrecer el alta.
        if (respuesta is CaeManager.Application.Inbound.CentrosPropios.CentrosPropiosDto propios)
            return !propios.PuedeCrear && propios.Centros.Count == 0;
        // El informe de permanencia: sin ninguna de sus tres listas.
        if (respuesta is CaeManager.Application.Inbound.AccesoFisico.Informes.InformePermanenciaDto informe)
            return informe.DiasLaborables == 0 && informe.PorTrabajador.Count == 0
                   && informe.PorEmpresaContratista.Count == 0 && informe.PorCentro.Count == 0;
        // El informe de cumplimiento: sin ningún Centro y con el total a cero.
        if (respuesta is CaeManager.Application.Inbound.ContratosAcceso.Informes.InformeCumplimientoInboundDto cumplimiento)
            return cumplimiento.Centros.Count == 0 && cumplimiento.Total.TotalAlDia == 0 && cumplimiento.Total.TotalNoAlDia == 0;
        // El selector de reclamación (IN-52a): sin ninguna Empresa contratista.
        if (respuesta is CaeManager.Application.Inbound.ContratosAcceso.Informes.ReclamacionRequisitosInboundDto reclamacion)
            return reclamacion.EmpresasContratistas.Count == 0;
        // La búsqueda de Trabajadores con acceso: ninguna fila y sin decir que hay más.
        if (respuesta is CaeManager.Application.Inbound.ContratosAcceso.AptosHoy.TrabajadoresConAccesoDto conAcceso)
            return conAcceso.Trabajadores.Count == 0 && !conAcceso.HayMas;
        // Los presentes ahora de un Centro: ninguno, con el total a cero y sin recuento por Empresa contratista.
        if (respuesta is CaeManager.Application.Inbound.AccesoFisico.Presentes.PresentesAhoraDto presentes)
            return presentes.Total == 0 && presentes.Presentes.Count == 0 && presentes.PorEmpresaContratista.Count == 0;
        // Las decisiones sin aplicar: ninguna y con el total a cero.
        if (respuesta is CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.VeredictosSinAplicarInboundDto sinAplicar)
            return sinAplicar.Total == 0 && sinAplicar.Veredictos.Count == 0;
        // ResultadoPaginado<T>: sin elementos y con total cero.
        var elementos = tipoRespuesta.GetProperty("Elementos")?.GetValue(respuesta) as System.Collections.IEnumerable;
        var total = tipoRespuesta.GetProperty("TotalElementos")?.GetValue(respuesta) as int?;
        return elementos is not null && !elementos.Cast<object>().Any() && total == 0;
    }
}
