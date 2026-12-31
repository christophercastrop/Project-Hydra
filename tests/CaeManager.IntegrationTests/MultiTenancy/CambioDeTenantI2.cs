using System.Security.Claims;
using CaeManager.Application.Auditoria;
using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Services;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using App = CaeManager.Application;

namespace CaeManager.IntegrationTests.MultiTenancy;

/// <summary>
/// Prueba de la frontera entre dos selecciones de Tenant de la misma sesión de Blazor.
/// El testigo sustituye al resto de la cadena, antes de validar los argumentos o escribir.
/// No acredita la visibilidad de una fila por su identificador en una selección vigente.
/// </summary>
public class CambioDeTenantI2
{
    private static readonly Lazy<ServiceDescriptor> Guarda = new(RegistroDeProduccion);

    public static TheoryData<string> Peticiones()
    {
        var datos = new TheoryData<string>();
        foreach (var comando in Comandos(Guid.NewGuid()))
            datos.Add(comando.GetType().FullName!);
        return datos;
    }

    [Theory]
    [MemberData(nameof(Peticiones))]
    public async Task Al_cambiar_de_Tenant_el_comando_de_la_pestana_anterior_se_rechaza_y_se_audita(string peticion)
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await CambiarAsync(a, b, peticion);
        await CambiarAsync(b, a, peticion);
    }

    private static ServiceDescriptor RegistroDeProduccion()
    {
        var registros = new ServiceCollection().AddApplication().ToList();
        var guarda = registros.Single(d => d.ImplementationType == typeof(GuardaPestanaObsoletaBehavior<,>));
        guarda.ServiceType.Should().Be(typeof(IPipelineBehavior<,>));
        registros.IndexOf(guarda).Should().BeLessThan(registros.FindIndex(
            d => d.ImplementationType == typeof(AutorizacionEscrituraBehavior<,>)));

        return guarda;
    }

    private static async Task CambiarAsync(Guid origen, Guid destino, string peticion)
    {
        var usuario = Guid.NewGuid();
        var proteccion = new EphemeralDataProtectionProvider();
        var registro = new RegistroSeleccionVigente();
        ClienteActivoSeleccionado Seleccionar(Guid tenant)
        {
            var http = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.NameIdentifier, usuario.ToString()),
                     new Claim(SignInManagerCuentaDesactivada.ClaimSid, "sesion-i2")], "Prueba"))
            };
            http.Request.Headers.Cookie = ClienteActivoSeleccionado.NombreCookie + "=" +
                ClienteActivoSeleccionado.Proteger(proteccion, usuario, tenant, Guid.NewGuid());
            var seleccion = new ClienteActivoSeleccionado(new Accesor(http), proteccion);
            seleccion.TenantIdSeleccionado.Should().Be(tenant);
            seleccion.AdoptarComoVigente(registro);
            return seleccion;
        }

        var anterior = Seleccionar(origen);
        var auditoria = new Auditoria();
        IServiceCollection servicios = new ServiceCollection();
        servicios.Add(Guarda.Value);
        servicios.AddSingleton<IGuardaSeleccionVigente>(new GuardaSeleccionVigente(anterior, registro));
        servicios.AddSingleton<IRegistroCambioContexto>(auditoria);
        servicios.AddTransient(typeof(IPipelineBehavior<,>), typeof(Testigo<,>));
        await using var proveedor = servicios.BuildServiceProvider();
        var mediador = new Mediator(proveedor);
        var comando = Comandos(origen).Single(c => c.GetType().FullName == peticion);
        var paso = await Assert.ThrowsAsync<LlegoAlTestigo>(() => mediador.Send((object)comando));
        paso.Comando.Should().BeSameAs(comando);
        auditoria.Rechazos.Should().BeEmpty();

        var nueva = Seleccionar(destino);
        nueva.ClaveSesion.Should().NotBeNull().And.Be(anterior.ClaveSesion);
        anterior.TenantIdSeleccionado.Should().Be(origen).And.NotBe(destino);
        var respuesta = await mediador.Send((object)comando);
        var fallo = respuesta.Should().BeAssignableTo<Result>().Which;
        fallo.EsFallido.Should().BeTrue("se cambió de Tenant antes de enviar {0}", peticion);
        fallo.Error.Codigo.Should().Be("Contexto.SeleccionObsoleta");
        auditoria.Rechazos.Should().ContainSingle().Which.Should()
            .Be((comando.GetType().Name, SeleccionNoVigente.CambiadaEnOtraPestana));
    }

    private sealed class Accesor(HttpContext contexto) : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; } = contexto;
    }

    private sealed class LlegoAlTestigo(object comando) : Exception
    {
        internal object Comando => comando;
    }

    private sealed class Testigo<TPeticion, TRespuesta> : IPipelineBehavior<TPeticion, TRespuesta>
        where TPeticion : notnull
    {
        public Task<TRespuesta> Handle(TPeticion request, RequestHandlerDelegate<TRespuesta> next,
            CancellationToken cancellationToken) => throw new LlegoAlTestigo(request);
    }

    private sealed class Auditoria : IRegistroCambioContexto
    {
        internal List<(string, SeleccionNoVigente)> Rechazos { get; } = [];

        public Task RegistrarCambioAsync(Guid tenantDestinoId, Guid? asignacionOperacionId, string origen,
            string versionSeleccion, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task RegistrarRechazoAsync(string comando, SeleccionNoVigente motivo, CancellationToken cancellationToken)
        {
            Rechazos.Add((comando, motivo));
            return Task.CompletedTask;
        }
    }

    // Los argumentos solo sirven para construir mensajes de producción. La guarda precede a la validación.
    private static IEnumerable<ICommandBase> Comandos(Guid tenant)
    {
        var id = Guid.NewGuid();
        var dia = new DateOnly(2026, 12, 1);
        // El testigo corta antes del manejador. Aquí solo hay objetos en memoria y se usan sus propias versiones.
        var acreditacion = new AcreditacionDocumentoPlataforma(id, Guid.NewGuid());
        acreditacion.MarcarSubida();
        var cuenta = new ApplicationUser { Id = id, TenantId = tenant };
        var versionCuenta = App.Usuarios.VersionCuenta.DesdeSello(cuenta.ConcurrencyStamp);
        yield return new App.ApiKeys.Commands.GenerarClaveApi.GenerarClaveApiCommand(id, "Prueba I2", null, "Prueba I2");
        yield return new App.ApiKeys.Commands.RevocarClaveApiDeMiOrganizacion.RevocarClaveApiDeMiOrganizacionCommand(id);
        yield return new App.Asignaciones.Commands.CrearAsignaciones.CrearAsignacionesCommand([id], [id], dia);
        yield return new App.Asignaciones.Commands.DarDeBajaAsignaciones.DarDeBajaAsignacionesCommand([id], dia);
        yield return new App.AsistenteIa.Edicion.CompletarPlanTareaAsistenteCommand(id, id, 1, []);
        yield return new App.AsistenteIa.Tareas.Commands.ActualizarPasoTareaAsistenteCommand(id, id, "Prueba I2", null, ["i2@example.test"], []);
        yield return new App.AsistenteIa.Tareas.Commands.ConfirmarPlanTareaAsistenteCommand(id, id);
        yield return new App.AsistenteIa.Tareas.Commands.GuardarPlanTareaAsistenteCommand(id, [], true);
        yield return new App.Blindaje42.Commands.RegistrarRespuestaCertificacionTgss.RegistrarRespuestaCertificacionTgssCommand(id, default, dia);
        yield return new App.CapacidadesTenant.Commands.ConcederCapacidadTenant.ConcederCapacidadTenantCommand(id, default);
        yield return new App.Centros.Commands.CrearCanalGestion.CrearCanalGestionCommand(id, default, "Prueba I2", null, null, null, null, null, null, null);
        yield return new App.Centros.Commands.EditarCanalGestion.EditarCanalGestionCommand(id, "Prueba I2", null, null, null, null, null);
        yield return new App.Centros.Commands.EliminarCanalGestion.EliminarCanalGestionCommand(id);
        yield return new App.Centros.Commands.EliminarCentros.EliminarCentrosCommand([id]);
        yield return new App.Centros.Commands.EstablecerDocumentacionRequeridaCentro.EstablecerDocumentacionRequeridaCentroCommand(id, id, true, null, true, null, null, null);
        yield return new App.Centros.Commands.MarcarCanalGestionPrincipal.MarcarCanalGestionPrincipalCommand(id);
        yield return new App.Clientes.Commands.EliminarCliente.EliminarClienteCommand(id);
        yield return new App.Clientes.Commands.GuardarAccesoPlataformaCae.GuardarAccesoPlataformaCaeCommand(id, id, null, null);
        yield return new App.Clientes.Commands.ReasignarEjecutivoCliente.ReasignarEjecutivoClienteCommand(id, null);
        yield return new App.Comercial.Commands.CambiarAddOnSubidaAutomatica.CambiarAddOnSubidaAutomaticaCommand(tenant, true);
        yield return new App.Comunicaciones.AlertasCriticas.DeshacerDerivacionAlertaCriticaCommand(id, id, id);
        yield return new App.Comunicaciones.Commands.ActualizarDocumentoDesdeAdjunto.ActualizarDocumentoDesdeAdjuntoCommand(id, id, null, null, dia, null, null);
        yield return new App.Comunicaciones.Commands.AprobarRecordatorioConversacion.AprobarRecordatorioConversacionCommand(id, id, "Prueba I2", id);
        yield return new App.Comunicaciones.Commands.AsignarEjecutivoConversacion.AsignarEjecutivoConversacionCommand(id, null, null);
        yield return new App.Comunicaciones.Commands.CambiarPrioridadConversacion.CambiarPrioridadConversacionCommand(id, default);
        yield return new App.Comunicaciones.Commands.ConfirmarIntencionConversacion.ConfirmarIntencionConversacionCommand(id, default);
        yield return new App.Comunicaciones.Commands.DescartarRecordatorioConversacion.DescartarRecordatorioConversacionCommand(id, id);
        yield return new App.Comunicaciones.Commands.DescartarSugerenciaVisita.DescartarSugerenciaVisitaCorreoCommand(id);
        yield return new App.Comunicaciones.Commands.EliminarMacro.EliminarMacroCommand(id, id);
        yield return new App.Comunicaciones.Commands.MigrarConversacionACorreo.MigrarConversacionACorreoCommand(id, "Prueba I2", "Prueba I2");
        yield return new App.Comunicaciones.Commands.ResponderConversacion.ResponderConversacionCommand(id, "Prueba I2", id);
        yield return new App.Comunicaciones.Commands.VincularConversacion.VincularConversacionCommand(id, id);
        yield return new App.ContactosSeguridad.Commands.ValidarContactoSeguridad.ValidarContactoSeguridadCommand(id);
        yield return new App.Cumplimiento.AceptacionContractual.ReenviarAcuseAceptacionContractualCommand();
        yield return new App.Cumplimiento.Commands.RevocarInstruccionTratamientoIaTenantPropietario.RevocarInstruccionTratamientoIaTenantPropietarioCommand(tenant, "Prueba I2");
        yield return new App.Cumplimiento.Subencargados.AvisarCambioSubencargadoCommand(id);
        yield return new App.Cumplimiento.Subencargados.RetirarSubencargadoCommand(id, "Prueba I2", Guid.NewGuid());
        yield return new App.Dashboard.ReabrirMesCuadroDireccionCommand(tenant, 1, 1, "Prueba I2");
        yield return new App.DerechosInteresado.Commands.RegistrarSolicitudDerechoInteresado.RegistrarSolicitudDerechoInteresadoCommand(default, default, dia, "Prueba I2", null, null);
        yield return new App.Documentos.Commands.AplicarDeteccionIaDocumento.AplicarDeteccionIaDocumentoCommand(id);
        yield return new App.Documentos.Commands.CambiarEstadoAcreditacionEnCentro.DeshacerCambioEstadoAcreditacionCommand(id, id, id, id);
        yield return new App.Documentos.Commands.ConfirmarSubidaDesdeExtension.ConfirmarSubidaDesdeExtensionCommand(id, id);
        yield return new App.Documentos.Commands.CorregirRevisionIaDocumento.CorregirRevisionIaDocumentoCommand(id, dia);
        yield return new App.Documentos.Commands.GuardarSelloEmpresa.GuardarSelloEmpresaCommand(id, [1]);
        yield return new App.Documentos.Commands.MarcarAcreditacionPendienteDeSubir.MarcarAcreditacionPendienteDeSubirCommand(acreditacion.Id, acreditacion.Version);
        yield return new App.Documentos.Commands.MarcarAcreditacionSubida.MarcarAcreditacionSubidaCommand(id, id);
        yield return new App.Documentos.Commands.ResolverRevisionIaDocumento.ResolverRevisionIaDocumentoCommand(id);
        yield return new App.Empresas.Commands.BorrarCredencialAccesoEmpresaContrasena.BorrarCredencialAccesoEmpresaContrasenaCommand(id);
        yield return new App.Empresas.Commands.EditarEmpresa.EditarEmpresaCommand(id, "Prueba I2", null, [id]);
        yield return new App.Empresas.Commands.EliminarEmpresas.EliminarEmpresasCommand([id]);
        yield return new App.Exportacion.SolicitarExportacionCompletaCommand();
        yield return new App.Facturacion.Commands.CrearTarifaCliente.CrearTarifaClienteCommand(id, default, 1m);
        yield return new App.Facturacion.LiquidacionesOperadorCae.MarcarCobroLiquidacionOperadorCaeCommand(tenant, 1, 1, default, null, null);
        yield return new App.Gestiones.Commands.CrearGestionesParaTrabajador.CrearGestionesParaTrabajadorCommand(id, id);
        yield return new App.HerramientasPdf.CrearDocumentosDesdeDivisionCommand([1], "Prueba I2", tenant, id, []);
        yield return new App.Importacion.Commands.EjecutarImportacionCombinada.EjecutarImportacionCombinadaCommand(new(id, [], [], [], [], [], []), true);
        yield return new App.Inbound.AccesoFisico.Presentes.ConfigurarMatrizConcurrenciaCentroCommand(id, null, []);
        yield return new App.Inbound.AccesoFisico.Presentes.PlanificarCentroCommand(id,
            new App.Inbound.AccesoFisico.Presentes.CrearZona("Zona I2"));
        yield return new App.Inbound.AccesoFisico.Registrar.RegistrarSalidaCommand(null, id, id, id);
        yield return new App.Incidencias.Commands.EditarIncidencia.EditarIncidenciaCommand(id, null, default, default, dia, "Prueba I2");
        yield return new App.Incidencias.Commands.EliminarIncidencias.EliminarIncidenciasCommand([id]);
        yield return new App.Integraciones.Commands.ActualizarLineaWhatsApp.ActualizarLineaWhatsAppCommand(id, id, null, default, null, [id], null);
        yield return new App.Integraciones.Commands.CambiarConectorApiProveedorPlataforma.CambiarConectorApiProveedorPlataformaCommand(id, true);
        yield return new App.Integraciones.Commands.CrearLineaWhatsApp.CrearLineaWhatsAppCommand("Prueba I2", "Prueba I2", "Prueba I2", "Prueba I2", "Prueba I2", default, null, [id], null, null);
        yield return new App.Integraciones.Commands.GuardarConexionPlataformaCae.GuardarConexionPlataformaCaeCommand(id, "Prueba I2", "Prueba I2");
        yield return new App.Integraciones.Commands.RepararMarcaHueco.RepararMarcaHuecoCommand(id);
        yield return new App.Notificaciones.Commands.MarcarNotificacionLeida.MarcarNotificacionLeidaCommand(id);
        yield return new App.Operaciones.ApoyoCartera.Commands.DesasignarmeDeApoyoCommand(id);
        yield return new App.Operaciones.ApoyoCartera.Commands.RetirarApoyoConcedidoCommand(id);
        yield return new App.Operaciones.ApoyoCartera.Commands.RevocarApoyoCarteraCommand(id);
        yield return new App.Operaciones.IncorporacionCartera.Commands.RechazarSolicitudIncorporacionCarteraCommand(id);
        yield return new App.Operaciones.IncorporacionCartera.Commands.SolicitarIncorporacionCarteraCommand(tenant, "Prueba I2");
        yield return new App.Plantillas.Commands.ConfirmarPlantillaDocumentoVersion.ConfirmarPlantillaDocumentoVersionCommand(id);
        yield return new App.Plantillas.Commands.GenerarDocumentoIndividual.GenerarDocumentoIndividualCommand(id, id);
        yield return new App.Plantillas.Commands.IniciarLoteGeneracionDocumentos.IniciarLoteGeneracionDocumentosCommand(id, [id]);
        yield return new App.Plataforma.Commands.AbrirSesionPrivilegiada.AbrirSesionPrivilegiadaCommand(id, tenant, "Prueba I2", 1);
        yield return new App.Plataforma.Commands.RevocarConcesionPrivilegio.RevocarConcesionPrivilegioCommand(id);
        yield return new App.Proyectos.Commands.ActualizarProyecto.ActualizarProyectoCommand(id, "Prueba I2", null, null);
        yield return new App.Proyectos.Commands.CrearProyecto.CrearProyectoCommand(id, id, "Prueba I2", dia, null, null);
        yield return new App.Proyectos.Commands.EliminarProyecto.EliminarProyectoCommand(id);
        yield return new App.Proyectos.Commands.RequisitosEvento.QuitarRequisitoEventoCommand(id, id);
        yield return new App.Reclamaciones.Commands.EnviarReclamacionEmpresa.EnviarReclamacionEmpresaCommand(id, [id]);
        yield return new App.Reportes.Commands.RegistrarHistorialInforme.RegistrarHistorialInformeCommand("Prueba I2", null, null);
        yield return new App.Retencion.Commands.CancelarPurgaCommand(id, "Prueba I2");
        yield return new App.Retencion.Commands.EjecutarPurgaCommand(id);
        yield return new App.Retencion.Commands.ProgramarPurgaCommand(id, dia);
        yield return new App.Seguridad.Incidentes.Aviso.Commands.ConfirmarYEnviarPrimerAviso.ConfirmarYEnviarPrimerAvisoCommand(id, new("a", "b", "c", "d", "e"));
        yield return new App.Seguridad.Incidentes.Aviso.Commands.EnviarNotificacionCompleta.EnviarNotificacionCompletaCommand(id, new("a", "b", "c", "d", "e"));
        yield return new App.Subcontratas.Commands.CambiarNivelServicioSubcontrata.CambiarNivelServicioSubcontrataCommand(id, default);
        yield return new App.Subcontratas.Commands.EditarSubcontrata.EditarSubcontrataCommand(id, "Prueba I2", null, [id], [id]);
        yield return new App.Subcontratas.Commands.EliminarSubcontratas.EliminarSubcontratasCommand([id]);
        yield return new App.Subcontratas.Commands.GuardarCredencialAccesoSubcontrata.GuardarCredencialAccesoSubcontrataCommand(id, null, null, null, null);
        yield return new App.Tenants.Commands.AbrirAccesoSoporte.AbrirAccesoSoporteCommand(id, "Prueba I2", 1);
        yield return new App.Tenants.Commands.DesactivarDelegacionTenant.DesactivarDelegacionTenantCommand(id);
        yield return new App.Tenants.Commands.ReactivarTenant.ReactivarTenantCommand(tenant);
        yield return new App.Tenants.Commands.SuspenderTenant.SuspenderTenantCommand(tenant);
        yield return new App.TiposDocumento.Commands.ActualizarLecturaIaCliente.ActualizarLecturaIaClienteCommand(id, id, true);
        yield return new App.TiposDocumento.Commands.ActualizarPerfilDocumentoOficialGlobal.ActualizarPerfilDocumentoOficialGlobalCommand(id, default);
        yield return new App.TiposDocumento.Commands.CrearTipoDocumento.CrearTipoDocumentoCommand("Prueba I2", null, true, 1, default, default, default, null, null, null, null, null, [id]);
        yield return new App.TiposDocumento.Commands.EstablecerToleranciaClienteEmpresarial.EstablecerToleranciaClienteEmpresarialCommand(id, id, null);
        yield return new App.Usuarios.Commands.AsignarCarteraGestorCae.AsignarResponsabilidadInboundCommand(id, tenant);
        yield return new App.Usuarios.Commands.AsignarRolACuenta.AsignarRolACuentaCommand(cuenta.Id, Roles.GestorCae, versionCuenta);
        yield return new App.Usuarios.Commands.CorregirCorreoCuentaPendiente.CorregirCorreoCuentaPendienteCommand(id, "Prueba I2");
        yield return new App.Usuarios.Commands.EliminarUsuarioPendiente.EliminarUsuarioPendienteCommand(cuenta.Id, versionCuenta);
        yield return new App.VigilanciaNormativa.Commands.MarcarAvisoRevisionNormativaRevisado.MarcarAvisoRevisionNormativaRevisadoCommand(id, null);
        yield return new App.Visitas.Commands.CancelarVisitas.CancelarVisitasCommand([id]);
        yield return new App.Visitas.Commands.EnviarPaqueteAcreditacionVisita.EnviarPaqueteAcreditacionVisitaCommand(id, id, id, ["i2@example.test"], "Prueba I2", "Prueba I2", []);
        yield return new App.Visitas.Commands.QuitarTrabajadorDeVisita.QuitarTrabajadorDeVisitaCommand(id, id);
        yield return new App.Visitas.Commands.ReactivarVisita.ReactivarVisitaCommand(id, id);
    }
}
