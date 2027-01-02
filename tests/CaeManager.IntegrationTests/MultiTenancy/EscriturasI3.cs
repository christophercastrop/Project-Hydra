using CaeManager.Application.ApiKeys.Commands.RevocarClaveApi;
using CaeManager.Application.Asignaciones.Commands.CrearAsignacion;
using CaeManager.Application.Asignaciones.Commands.DarDeBajaAsignacion;
using CaeManager.Application.Asignaciones.Commands.ReactivarAsignacion;
using CaeManager.Application.AsistenteIa.Edicion;
using CaeManager.Application.AsistenteIa.Tareas.Commands;
using CaeManager.Application.Blindaje42.Commands.SolicitarCertificacionTgss;
using CaeManager.Application.BusquedaGlobal.Commands.RegistrarUsoReciente;
using CaeManager.Application.CapacidadesTenant.Commands.RevocarCapacidadTenant;
using CaeManager.Application.Centros.Commands.CrearCentro;
using CaeManager.Application.Centros.Commands.EditarCentro;
using CaeManager.Application.Centros.Commands.EliminarCentro;
using CaeManager.Application.Centros.Commands.EliminarDocumentacionRequeridaCentro;
using CaeManager.Application.Centros.Commands.EstablecerGestionCaeCentro;
using CaeManager.Application.Clientes.Commands.EditarCliente;
using CaeManager.Application.Clientes.Commands.EliminarClientes;
using CaeManager.Application.Clientes.Commands.GuardarPlataformaCaeCliente;
using CaeManager.Application.Comercial.Commands.ActualizarEstadoComercialTenant;
using CaeManager.Application.Comercial.Commands.RegistrarSuscripcionTenant;
using CaeManager.Application.Comunicaciones.AlertasCriticas;
using CaeManager.Application.Comunicaciones.Commands.AplicarMacro;
using CaeManager.Application.Comunicaciones.Commands.AsignarClienteConversacion;
using CaeManager.Application.Comunicaciones.Commands.CambiarEstadoConversacion;
using CaeManager.Application.Comunicaciones.Commands.ConfirmarClasificacionRuidoMensaje;
using CaeManager.Application.Comunicaciones.Commands.CrearMacro;
using CaeManager.Application.Comunicaciones.Commands.DescartarSugerenciaGestion;
using CaeManager.Application.Comunicaciones.Commands.DetectarActualizacionDocumentoDesdeAdjunto;
using CaeManager.Application.Comunicaciones.Commands.EditarMacro;
using CaeManager.Application.Comunicaciones.Commands.EnviarMensajeNuevo;
using CaeManager.Application.Comunicaciones.Commands.PedirPrioridadValidacion;
using CaeManager.Application.Comunicaciones.Commands.RestaurarRecordatorioConversacion;
using CaeManager.Application.Configuracion.Commands.ActualizarEstadoAutomatizacion;
using CaeManager.Application.ContactosSeguridad.Commands.RechazarContactoSeguridad;
using CaeManager.Application.Cumplimiento.AceptacionContractual;
using CaeManager.Application.Cumplimiento.Commands.RegistrarInstruccionTratamientoIaTenantPropietario;
using CaeManager.Application.Cumplimiento.Subencargados;
using CaeManager.Application.Dashboard.TarifasOperadorCae;
using CaeManager.Application.Documentos.Commands.AceptarDeteccionesIaEnBloque;
using CaeManager.Application.Documentos.Commands.CambiarEstadoAcreditacionEnCentro;
using CaeManager.Application.Documentos.Commands.ConfirmarDocumentoPropuestoPorIa;
using CaeManager.Application.Documentos.Commands.ConfirmarSubidaDesdeExtension;
using CaeManager.Application.Documentos.Commands.DetectarCamposDocumento;
using CaeManager.Application.Documentos.Commands.FirmarDocumentoEnCampo;
using CaeManager.Application.Documentos.Commands.MarcarAcreditacionAceptada;
using CaeManager.Application.Documentos.Commands.MarcarAcreditacionRechazada;
using CaeManager.Application.Documentos.Commands.RenovarDocumento;
using CaeManager.Application.Documentos.Commands.VolverAAnalizarListado;
using CaeManager.Application.Empresas.Commands.CrearEmpresa;
using CaeManager.Application.Empresas.Commands.EliminarEmpresa;
using CaeManager.Application.Empresas.Commands.GuardarCredencialAccesoEmpresa;
using CaeManager.Application.Facturacion.Commands.ActualizarTarifaCliente;
using CaeManager.Application.Facturacion.Commands.EliminarTarifaCliente;
using CaeManager.Application.Gestiones.Commands.CompletarGestion;
using CaeManager.Application.Gestiones.Commands.EliminarGestion;
using CaeManager.Application.Importacion.Commands.EjecutarImportacionMaestra;
using CaeManager.Application.Inbound.AccesoFisico.PlantillasCredencial;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using CaeManager.Application.Incidencias.Commands.CrearIncidencia;
using CaeManager.Application.Incidencias.Commands.EliminarIncidencia;
using CaeManager.Application.Incidencias.Commands.MarcarResueltaIncidencia;
using CaeManager.Application.Integraciones.Commands.CambiarActivoProveedorPlataforma;
using CaeManager.Application.Integraciones.Commands.ConectarBuzonMicrosoft365;
using CaeManager.Application.Integraciones.Commands.DesconectarBuzon;
using CaeManager.Application.Integraciones.Commands.ReactivarConexion;
using CaeManager.Application.Integraciones.Commands.RetirarConexionPlataformaCae;
using CaeManager.Application.Operaciones.ApoyoCartera.Commands;
using CaeManager.Application.Operaciones.IncorporacionCartera.Commands;
using CaeManager.Application.Plantillas.Commands.AgregarVersionPlantilla;
using CaeManager.Application.Plantillas.Commands.CrearPlantillaDocumento;
using CaeManager.Application.Plantillas.Commands.DetectarCamposPlantilla;
using CaeManager.Application.Plantillas.Commands.GuardarElementosPlantilla;
using CaeManager.Application.Plantillas.Commands.ProcesarItemLoteGeneracion;
using CaeManager.Application.Plataforma.Commands.CerrarSesionPrivilegiada;
using CaeManager.Application.Plataforma.OrdenMenu;
using CaeManager.Application.Proyectos.Commands.AsignarTecnicoProyecto;
using CaeManager.Application.Proyectos.Commands.DesasignarTecnicoProyecto;
using CaeManager.Application.Proyectos.Commands.RequisitosEvento;
using CaeManager.Application.Reclamaciones.Commands.EnviarReclamacion;
using CaeManager.Application.Reclamaciones.Commands.PrepararVistaPreviaReclamacion;
using CaeManager.Application.Retencion.Commands;
using CaeManager.Application.Seguridad.Incidentes.Aviso.Commands.DecidirIncidenteSeguridad;
using CaeManager.Application.Subcontratas.Commands.ActualizarVerificacionExterna;
using CaeManager.Application.Subcontratas.Commands.CrearSubcontrata;
using CaeManager.Application.Subcontratas.Commands.EliminarSubcontrata;
using CaeManager.Application.Subcontratas.Commands.EliminarVerificacionExterna;
using CaeManager.Application.Subcontratas.Commands.RegistrarVerificacionExterna;
using CaeManager.Application.Telemetria.Commands.RegistrarTramoGestion;
using CaeManager.Application.Tenants.Commands.CrearTenantPropietarioDeOperadorCaeExterno;
using CaeManager.Application.Tenants.Commands.ReactivarDelegacionTenant;
using CaeManager.Application.Tenants.Commands.RevocarAsignacionOperadorDelegado;
using CaeManager.Application.TiposDocumento.Commands.ActualizarDeteccionTrabajadoresGlobal;
using CaeManager.Application.TiposDocumento.Commands.ActualizarLecturaIaGlobal;
using CaeManager.Application.TiposDocumento.Commands.ActualizarVerificacionIaGlobal;
using CaeManager.Application.TiposDocumento.Commands.EditarTipoDocumento;
using CaeManager.Application.Usuarios.Commands.AsignarCarteraGestorCae;
using CaeManager.Application.Usuarios.Commands.CambiarActivacionUsuario;
using CaeManager.Application.Usuarios.Commands.CrearUsuario;
using CaeManager.Application.Usuarios.Commands.GenerarActivacionUsuario;
using CaeManager.Application.Visitas.Commands.CancelarVisita;
using CaeManager.Application.Visitas.Commands.EditarVisita;
using CaeManager.Application.Visitas.Commands.MarcarNotificadoCliente;
using CaeManager.Application.Visitas.Commands.ReabrirExpedienteVisita;
using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Plantillas;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Seed;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.IntegrationTests.MultiTenancy;

/// <summary>
/// Se conserva el Tenant propietario y se cambia la identidad. El positivo termina en la continuación
/// del control de rol, antes de validar el contenido o de ejecutar acciones de negocio. La negativa
/// recorre el mediador real con la misma petición.
/// </summary>
internal static class EscriturasI3
{
    private const string Nombre = CatalogoPilotoOutbound.NombreTenantD;

    internal static async Task<HashSet<Type>> ComprobarAsync(
        EscalaYAislamientoFixture datos, LadoOperadorCae propio, LadoOperadorCae otro)
    {
        var tenant = propio.Tenants[Nombre];
        var ficha = datos.FichaDe(propio, Nombre);
        var admitidas = await datos.ComoGestorEnAsync(propio, Nombre,
            sp => RecorrerAsync(sp, ficha, tenant, autorizado: true));
        var rechazadas = await datos.Arnes.ComoCuentaAsync(otro.NombreTenantOperador, otro.CorreoGestorDe(Nombre),
            async sp =>
            {
                using (AmbitoTenantExplicito.Establecer(tenant))
                    return await RecorrerAsync(sp, ficha, tenant, autorizado: false);
            });

        admitidas.Usuario.Should().NotBe(rechazadas.Usuario);
        admitidas.Origen.Should().NotBe(rechazadas.Origen);
        admitidas.Tipos.Should().NotBeEmpty().And.BeEquivalentTo(rechazadas.Tipos);
        return admitidas.Tipos;
    }

    private static async Task<(Guid Usuario, Guid Origen, HashSet<Type> Tipos)> RecorrerAsync(
        IServiceProvider sp, IdsFicha ficha, Guid tenant, bool autorizado)
    {
        var usuario = sp.GetRequiredService<ICurrentUserService>();
        var usuarioId = await usuario.ObtenerUsuarioActualIdAsync() ?? throw new InvalidOperationException();
        var origen = await usuario.ObtenerTenantOrigenIdAsync() ?? throw new InvalidOperationException();
        origen.Should().NotBe(tenant);
        var actual = sp.GetRequiredService<ITenantActual>();
        actual.TenantId.Should().Be(tenant);
        var sesion = sp.GetRequiredService<ISesionPrivilegiadaActual>();
        (await sesion.ObtenerAsync()).Should().BeNull();
        (await usuario.ObtenerRolEfectivoAsync()).Should().Be(autorizado ? Roles.GestorCae : null);
        var db = sp.GetRequiredService<CaeManagerDbContext>();
        var runtime = await db.Database.SqlQueryRaw<bool>("""
            SELECT current_user = 'cae_app_runtime' AND NOT rolsuper AND NOT rolbypassrls
                AND row_security_active('public."Centros"'::regclass) AS "Value"
            FROM pg_roles WHERE rolname = current_user
            """).SingleAsync();
        runtime.Should().BeTrue();
        var sender = sp.GetRequiredService<ISender>();
        var tipos = new HashSet<Type>();

        async Task ProbarAsync<TPeticion>(TPeticion orden) where TPeticion : ICommandBase
        {
            actual.TenantId.Should().Be(tenant);
            if (autorizado)
            {
                var pasos = 0;
                var guarda = new AutorizacionEscrituraBehavior<TPeticion, Result>(usuario, sesion, actual);
                var resultado = await guarda.Handle(orden, _ =>
                {
                    pasos++;
                    return Task.FromResult(Result.Exito());
                }, default);
                resultado.EsExitoso.Should().BeTrue("control positivo de {0}", typeof(TPeticion).Name);
                pasos.Should().Be(1);
            }
            else
            {
                var respuesta = await sender.Send((object)orden);
                var rechazo = respuesta.Should().BeAssignableTo<Result>().Which;
                rechazo.EsFallido.Should().BeTrue("no existe Asignación de Cartera para {0}", typeof(TPeticion).Name);
                rechazo.Error.Codigo.Should().Be("Autorizacion.SoloLectura", typeof(TPeticion).Name);
            }
            tipos.Add(typeof(TPeticion)).Should().BeTrue();
        }

        // Los campos de negocio solo dan forma a la petición. El control de rol precede a su validación.
        var centro = ficha.Centro!.Value;
        var clienteEmpresarial = ficha.Cliente!.Value;
        var empresa = ficha.Empresa!.Value;
        var trabajador = ficha.Trabajador!.Value;
        var id = new Guid("818446b2-25ce-428d-b56e-a76d07d558ed");
        var version = new Guid("a27c2ca9-f4a7-45dd-8b05-77fd4583d0e7");
        var ahora = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var hoy = DateOnly.FromDateTime(ahora);

        await ProbarAsync(new RevocarClaveApiCommand(id, id));
        await ProbarAsync(new CrearAsignacionCommand(trabajador, centro, hoy));
        await ProbarAsync(new DarDeBajaAsignacionCommand(id, hoy));
        await ProbarAsync(new ReactivarAsignacionCommand(id));
        await ProbarAsync(new EjecutarPlanTareaAsistenteCommand(id));
        await ProbarAsync(new AgregarTurnoTareaAsistenteCommand(id, default, "I3"));
        await ProbarAsync(new DescartarTareaAsistenteCommand(id));
        await ProbarAsync(new ProponerPlanDeTareaAsistenteCommand(id));
        await ProbarAsync(new SolicitarCertificacionTgssCommand(empresa, clienteEmpresarial, hoy, null));
        await ProbarAsync(new RegistrarUsoRecienteCommand("I3", null, "I3", null, "I3"));
        await ProbarAsync(new RevocarCapacidadTenantCommand(id, default, id));
        await ProbarAsync(new CrearCentroCommand(clienteEmpresarial, empresa, "I3", null, null, null, null));
        await ProbarAsync(new EditarCentroCommand(centro, "I3", null, null, null, null));
        await ProbarAsync(new EliminarCentroCommand(centro));
        await ProbarAsync(new EliminarDocumentacionRequeridaCentroCommand(centro, id));
        await ProbarAsync(new EstablecerGestionCaeCentroCommand(centro, default));
        await ProbarAsync(new EditarClienteCommand(clienteEmpresarial, "I3", "I3", true, null));
        await ProbarAsync(new EliminarClientesCommand([id]));
        await ProbarAsync(new GuardarPlataformaCaeClienteCommand(clienteEmpresarial, "I3", null, null));
        await ProbarAsync(new ActualizarEstadoComercialTenantCommand(tenant));
        await ProbarAsync(new RegistrarSuscripcionTenantCommand(tenant, "I3", null));
        await ProbarAsync(new ResolverAlertaCriticaCommand(id, id, true));
        await ProbarAsync(new AplicarMacroCommand(id, id));
        await ProbarAsync(new AsignarClienteConversacionCommand(id, clienteEmpresarial, version));
        await ProbarAsync(new CambiarEstadoConversacionCommand(id, default));
        await ProbarAsync(new ConfirmarClasificacionRuidoMensajeCommand(id));
        await ProbarAsync(new CrearMacroCommand("I3", "I3", clienteEmpresarial));
        await ProbarAsync(new DescartarSugerenciaGestionCorreoCommand(id));
        await ProbarAsync(new DetectarActualizacionDocumentoDesdeAdjuntoCommand(id));
        await ProbarAsync(new EditarMacroCommand(id, "I3", "I3", clienteEmpresarial));
        await ProbarAsync(new EnviarMensajeNuevoCommand(id, ["i3@example.test"], "I3", "I3"));
        await ProbarAsync(new PedirPrioridadValidacionCommand(centro, ["i3@example.test"], "I3", "I3"));
        await ProbarAsync(new RestaurarRecordatorioConversacionCommand(id, id));
        await ProbarAsync(new ActualizarEstadoAutomatizacionCommand("I3", true));
        await ProbarAsync(new RechazarContactoSeguridadCommand(id, "I3"));
        await ProbarAsync(new AceptarDocumentosContractualesCommand([], true, null));
        await ProbarAsync(new RegistrarInstruccionTratamientoIaTenantPropietarioCommand(tenant, "I3", "I3"));
        await ProbarAsync(new ActivarSubencargadoCommand(id));
        await ProbarAsync(new ObjetarSubencargadoCommand(id, "I3", tenant));
        await ProbarAsync(new FijarTarifasOperadorCaeCommand(tenant, "I3", []));
        await ProbarAsync(new AceptarDeteccionesIaEnBloqueCommand([id]));
        await ProbarAsync(new CambiarEstadoAcreditacionEnCentroCommand(centro, id, default, hoy, null, null, version));
        await ProbarAsync(new ConfirmarDocumentoPropuestoPorIaCommand(
            trabajador, id, hoy, null, "I3", PropuestaIaDocumento.Vacia));
        await ProbarAsync(new DeshacerSubidaDesdeExtensionCommand(id, id, version));
        await ProbarAsync(new DetectarCamposDocumentoCommand([1], "I3.pdf", AmbitoAplicacion.Trabajador));
        await ProbarAsync(new FirmarDocumentoEnCampoCommand(id, null, null));
        await ProbarAsync(new MarcarAcreditacionAceptadaCommand(id, VigenciaEnPlataforma.NoVenceAqui, version));
        await ProbarAsync(new MarcarAcreditacionRechazadaCommand(id, default, "I3", version));
        await ProbarAsync(new RenovarDocumentoCommand(id, hoy, null, null, null));
        await ProbarAsync(new VolverAAnalizarListadoCommand(id));
        await ProbarAsync(new CrearEmpresaCommand("I3", null, [clienteEmpresarial]));
        await ProbarAsync(new EliminarEmpresaCommand(empresa));
        await ProbarAsync(new GuardarCredencialAccesoEmpresaCommand(empresa, null, null, null, null));
        await ProbarAsync(new ActualizarTarifaClienteCommand(id, 10m, "I3"));
        await ProbarAsync(new EliminarTarifaClienteCommand(id));
        await ProbarAsync(new CompletarGestionCommand(id, true));
        await ProbarAsync(new EliminarGestionCommand(id));
        await ProbarAsync(new EjecutarImportacionMaestraCommand(new(id, [], [], [], [], [], [], []), true, "I3", "I3"));
        await ProbarAsync(new CrearOActualizarPlantillaCredencialCommand([], null, version));
        await ProbarAsync(new GestionarSucesoCentroCommand(centro, new CerrarSuceso(id, version)));
        await ProbarAsync(new RegistrarEntradaCommand(null, centro, id));
        await ProbarAsync(new RegistrarSalidaManualCommand(centro, id));
        await ProbarAsync(new CrearIncidenciaCommand(centro, trabajador, default, default, hoy, "I3"));
        await ProbarAsync(new EliminarIncidenciaCommand(id));
        await ProbarAsync(new MarcarResueltaIncidenciaCommand(id, true));
        await ProbarAsync(new CambiarActivoProveedorPlataformaCommand(id, true));
        await ProbarAsync(new ConectarBuzonMicrosoft365Command("I3", "I3", clienteEmpresarial, "I3", null, "I3", "I3"));
        await ProbarAsync(new DesconectarBuzonCommand(id));
        await ProbarAsync(new ReactivarConexionCommand(id));
        await ProbarAsync(new RetirarConexionPlataformaCaeCommand(id));
        await ProbarAsync(new AceptarPropuestaApoyoCarteraCommand(id));
        await ProbarAsync(new RechazarPropuestaApoyoCarteraCommand(id));
        await ProbarAsync(new RetirarPropuestaApoyoCarteraCommand(id));
        await ProbarAsync(new AceptarSolicitudIncorporacionCarteraCommand(id));
        await ProbarAsync(new RevocarIncorporacionCarteraCommand(id));
        await ProbarAsync(new AgregarVersionPlantillaCommand(id, [1], "I3"));
        await ProbarAsync(new CrearPlantillaDocumentoCommand("I3", default, default, id, [1], "I3"));
        await ProbarAsync(new DetectarCamposPlantillaCommand(id, [1], FormatoOrigenPlantilla.PdfVisual));
        await ProbarAsync(new GuardarElementosPlantillaCommand(id, []));
        await ProbarAsync(new ProcesarItemLoteGeneracionCommand(id));
        await ProbarAsync(new CerrarSesionPrivilegiadaCommand(id));
        await ProbarAsync(new GuardarOrdenMenuLateralCommand(["i3@example.test"], ["i3@example.test"], version));
        await ProbarAsync(new AsignarTecnicoProyectoCommand(id, trabajador, hoy));
        await ProbarAsync(new DesasignarTecnicoProyectoCommand(id, hoy));
        await ProbarAsync(new GuardarPlantillaRequisitosEventoCommand(id, "I3"));
        await ProbarAsync(new EnviarReclamacionCommand(clienteEmpresarial, [id]));
        await ProbarAsync(new PrepararVistaPreviaReclamacionCommand(default, id, [id]));
        await ProbarAsync(new BuscarDatosPurgablesCommand());
        await ProbarAsync(new DiagnosticarDatosPurgablesCommand());
        await ProbarAsync(new MarcarTenantAvisadoCommand(id));
        await ProbarAsync(new DecidirIncidenteSeguridadCommand(id, default, null));
        await ProbarAsync(new ActualizarVerificacionExternaSubcontrataCommand(id, hoy, default, null, null));
        await ProbarAsync(new CrearSubcontrataCommand("I3", null, [clienteEmpresarial], [empresa]));
        await ProbarAsync(new EliminarSubcontrataCommand(id));
        await ProbarAsync(new EliminarVerificacionExternaSubcontrataCommand(id));
        await ProbarAsync(new RegistrarVerificacionExternaSubcontrataCommand(id, centro, id, hoy, default, null, null));
        await ProbarAsync(new RegistrarTramoGestionCommand(id, ahora.AddSeconds(-1), ahora, 1, default));
        await ProbarAsync(new CrearTenantPropietarioDeOperadorCaeExternoCommand(id, "I3"));
        await ProbarAsync(new ReactivarDelegacionTenantCommand(id));
        await ProbarAsync(new RevocarAsignacionOperadorDelegadoCommand(id));
        await ProbarAsync(new ActualizarDeteccionTrabajadoresGlobalCommand(id, true));
        await ProbarAsync(new ActualizarLecturaIaGlobalCommand(id, true));
        await ProbarAsync(new ActualizarVerificacionIaGlobalCommand(id, true));
        await ProbarAsync(new EditarTipoDocumentoCommand(
            id, "I3", default, true, 1, default, default, null, null, null, null, null, [centro]));
        await ProbarAsync(new AsignarCarteraGestorCaeCommand(id, [tenant], []));
        await ProbarAsync(new RetirarResponsabilidadInboundCommand(id, tenant));
        await ProbarAsync(new CambiarActivacionUsuarioCommand(id, true));
        await ProbarAsync(new CrearUsuarioCommand("I3", "I3", "I3", null, clienteEmpresarial, true));
        await ProbarAsync(new GenerarActivacionUsuarioCommand(id));
        await ProbarAsync(new CancelarVisitaCommand(id));
        await ProbarAsync(new EditarVisitaCommand(id, hoy, hoy, [trabajador], null));
        await ProbarAsync(new MarcarNotificadoClienteCommand(id, true));
        await ProbarAsync(new ReabrirExpedienteVisitaCommand(id, version, "I3"));
        return (usuarioId, origen, tipos);
    }
}
