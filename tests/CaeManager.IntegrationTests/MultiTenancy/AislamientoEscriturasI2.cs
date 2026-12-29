using CaeManager.Application.AsistenteIa.Tareas;
using CaeManager.Application.AsistenteIa.Tareas.Commands;
using CaeManager.Application.Blindaje42.Commands.RegistrarRespuestaCertificacionTgss;
using CaeManager.Application.Centros.Commands.EditarCanalGestion;
using CaeManager.Application.Centros.Commands.EliminarCanalGestion;
using CaeManager.Application.Centros.Commands.MarcarCanalGestionPrincipal;
using CaeManager.Application.Clientes.Commands.EliminarCliente;
using CaeManager.Application.Clientes.Commands.GuardarAccesoPlataformaCae;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.ConfirmarIntencionConversacion;
using CaeManager.Application.Comunicaciones.Commands.EliminarMacro;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.Acreditacion;
using CaeManager.Application.Documentos.Commands.CambiarEstadoAcreditacionEnCentro;
using CaeManager.Application.Documentos.Commands.ConfirmarSubidaDesdeExtension;
using CaeManager.Application.Documentos.Commands.MarcarAcreditacionPendienteDeSubir;
using CaeManager.Application.Documentos.Commands.MarcarAcreditacionSubida;
using CaeManager.Application.DerechosInteresado.Commands.RegistrarSolicitudDerechoInteresado;
using CaeManager.Application.Empresas.Commands.BorrarCredencialAccesoEmpresaContrasena;
using CaeManager.Application.Facturacion.Commands.CrearTarifaCliente;
using CaeManager.Application.Incidencias.Commands.EditarIncidencia;
using CaeManager.Application.Incidencias.Commands.EliminarIncidencias;
using CaeManager.Application.Notificaciones.Commands.MarcarNotificacionLeida;
using CaeManager.Application.Proyectos.Commands.ActualizarProyecto;
using CaeManager.Application.Proyectos.Commands.CrearProyecto;
using CaeManager.Application.Proyectos.Commands.EliminarProyecto;
using CaeManager.Application.Proyectos.Commands.RequisitosEvento;
using CaeManager.Application.Retencion.Commands;
using CaeManager.Application.Subcontratas.Commands.CambiarNivelServicioSubcontrata;
using CaeManager.Application.Subcontratas.Commands.GuardarCredencialAccesoSubcontrata;
using CaeManager.Application.TiposDocumento.Commands.ActualizarLecturaIaCliente;
using CaeManager.Application.TiposDocumento.Commands.ActualizarPerfilDocumentoOficialGlobal;
using CaeManager.Application.TiposDocumento.Commands.CrearTipoDocumento;
using CaeManager.Application.TiposDocumento.Commands.EstablecerToleranciaClienteEmpresarial;
using CaeManager.Application.Visitas.Commands.QuitarTrabajadorDeVisita;
using CaeManager.Application.Visitas.Commands.ReactivarVisita;
using CaeManager.Domain.AsistenteIa;
using CaeManager.Domain.Blindaje42;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.DerechosInteresado;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Facturacion;
using CaeManager.Domain.Incidencias;
using CaeManager.Domain.Retencion;
using CaeManager.Domain.Subcontratas;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CaeManager.IntegrationTests.MultiTenancy;

public partial class AislamientoG2Tests
{
    private async Task EscribirI2Async(MuestraI2 propia, MuestraI2 ajena, HashSet<Type> verificadas)
    {
        var d = propia.Datos;
        var otro = ajena.Datos;
        var hoy = DiaDeNegocio.Hoy();

        // Una sesión nueva por envío y por relectura. El control usa exactamente la misma instancia de la orden.
        async Task CambiarAsync<T, TEstado>(T orden, string codigo, Func<Sesion, T, Task<Result>> enviar,
            Func<Task<TEstado>> leer, TEstado antes, TEstado despues) where T : ICommandBase
        {
            (await leer()).Should().Be(antes);
            await using (var s = Abrir(otro))
            {
                var rechazo = await enviar(s, orden);
                rechazo.EsFallido.Should().BeTrue("rechazo de {0}", typeof(T).Name);
                rechazo.Error.Codigo.Should().Be(codigo);
            }
            (await leer()).Should().Be(antes, "el envío ajeno de {0} no debe alterar la fila", typeof(T).Name);
            await using (var s = Abrir(d))
            {
                var control = await enviar(s, orden);
                control.EsExitoso.Should().BeTrue("control de {0}, código {1}", typeof(T).Name, control.Error.Codigo);
            }
            (await leer()).Should().Be(despues);
            verificadas.Add(typeof(T)).Should().BeTrue();
        }

        var clienteEmpresarial = d.Centro.ClienteId;
        var tipo = d.Documento.TipoDocumentoId;
        var tarea = propia.Tarea;
        async Task<ModificacionTareaAsistente> ModificarAsync(Sesion s) =>
            new(new TareaAsistenteRepository(s.Db), new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(d.UsuarioId)),
                s.Usuario, new TenantActualAmbiental { TenantId = await s.Usuario.ObtenerTenantOrigenIdAsync() }, s.Db);
        async Task<EstadoTareaAsistente> EstadoTareaAsync() => (await ReleerAsync(d, _ => tarea)).Estado;
        await CambiarAsync(new GuardarPlanTareaAsistenteCommand(tarea.Id,
                [new PasoPlanTareaAsistenteDto("alta_centro", "{}", "Inicial", ["nombre"], [])], false),
            "TareaAsistente.NoEncontrada",
            async (s, c) => await new GuardarPlanTareaAsistenteCommandHandler(await ModificarAsync(s)).Handle(c, default),
            EstadoTareaAsync, EstadoTareaAsistente.Conversando, EstadoTareaAsistente.PlanEnBorrador);
        Guid paso;
        await using (var s = Abrir(d))
            paso = (await new TareaAsistenteRepository(s.Db).ObtenerDePersonaAsync(tarea.Id, d.UsuarioId))!.Pasos.Single().Id;
        await CambiarAsync(new ActualizarPasoTareaAsistenteCommand(tarea.Id, paso,
                """{"nombre":"Prueba I2"}""", "Completado", [], []), "TareaAsistente.NoEncontrada",
            async (s, c) => await new ActualizarPasoTareaAsistenteCommandHandler(await ModificarAsync(s)).Handle(c, default),
            EstadoTareaAsync, EstadoTareaAsistente.PlanEnBorrador, EstadoTareaAsistente.PlanListo);
        var lista = await ReleerAsync(d, _ => tarea);
        await CambiarAsync(new ConfirmarPlanTareaAsistenteCommand(tarea.Id, lista.Version), "TareaAsistente.NoEncontrada",
            async (s, c) => await new ConfirmarPlanTareaAsistenteCommandHandler(await ModificarAsync(s)).Handle(c, default),
            EstadoTareaAsync, EstadoTareaAsistente.PlanListo, EstadoTareaAsistente.Confirmada);

        var acreditacion = await ReleerAsync(d, _ => propia.Acreditacion);
        async Task<EstadoAcreditacion> EstadoAcreditacionAsync() =>
            (await ReleerAsync(d, _ => acreditacion)).Estado;
        await CambiarAsync(new MarcarAcreditacionSubidaCommand(acreditacion.Id, acreditacion.Version),
            "Acreditacion.NoEncontrada",
            (s, c) => new MarcarAcreditacionSubidaCommandHandler(new AcreditacionDocumentoPlataformaRepository(s.Db),
                new DocumentoRepository(s.Db), s.Alcance, s.Db, s.Db, s.Db).Handle(c, default),
            EstadoAcreditacionAsync, EstadoAcreditacion.PendienteDeSubir, EstadoAcreditacion.Subida);
        var marcada = await ReleerAsync(d, _ => acreditacion);
        marcada.Version.Should().NotBe(acreditacion.Version, "la subida debe invalidar la versión anterior");
        await CambiarAsync(new MarcarAcreditacionPendienteDeSubirCommand(acreditacion.Id, marcada.Version),
            "Acreditacion.NoEncontrada",
            (s, c) => new MarcarAcreditacionPendienteDeSubirCommandHandler(new AcreditacionDocumentoPlataformaRepository(s.Db),
                new DocumentoRepository(s.Db), s.Alcance, s.Db, s.Db, s.Db).Handle(c, default),
            EstadoAcreditacionAsync, EstadoAcreditacion.Subida, EstadoAcreditacion.PendienteDeSubir);

        static ConfirmarSubidaDesdeExtensionCommandHandler Extension(Sesion s) =>
            new(new AcreditacionDocumentoPlataformaRepository(s.Db), new DocumentoRepository(s.Db),
                s.Alcance, s.Db, s.Db, s.Db, s.Usuario, s.Db);
        var pendiente = await ReleerAsync(d, _ => acreditacion);
        await CambiarAsync(new ConfirmarSubidaDesdeExtensionCommand(acreditacion.Id, pendiente.Version,
                $"app.{propia.Dominio}"), "Acreditacion.NoEncontrada",
            async (s, c) => await Extension(s).Handle(c, default),
            EstadoAcreditacionAsync, EstadoAcreditacion.PendienteDeSubir, EstadoAcreditacion.Subida);
        var subida = await ReleerAsync(d, _ => acreditacion);
        subida.UltimoCambioEstadoAManoId.Should().NotBeNull();
        await CambiarAsync(new DeshacerCambioEstadoAcreditacionCommand(propia.CentroPortalId, acreditacion.Id,
                subida.UltimoCambioEstadoAManoId!.Value, subida.Version), "Acreditacion.NoEncontrada",
            (s, c) => new DeshacerCambioEstadoAcreditacionCommandHandler(new AcreditacionDocumentoPlataformaRepository(s.Db),
                new DocumentoRepository(s.Db), s.Db, s.Alcance, s.Db, s.Db).Handle(c, default),
            EstadoAcreditacionAsync, EstadoAcreditacion.Subida, EstadoAcreditacion.PendienteDeSubir);

        await CambiarAsync(new ActualizarPerfilDocumentoOficialGlobalCommand(tipo, PerfilDocumentoOficial.CorrienteTgss),
            "TipoDocumento.NoEncontrado",
            (s, c) => new ActualizarPerfilDocumentoOficialGlobalCommandHandler(new TipoDocumentoRepository(s.Db),
                s.Db, s.Usuario).Handle(c, default),
            async () =>
            {
                await using var s = Abrir(d);
                return await s.Db.TiposDocumento.Where(x => x.Id == tipo).Select(x => x.PerfilDocumentoOficial).SingleAsync();
            }, PerfilDocumentoOficial.Ninguno, PerfilDocumentoOficial.CorrienteTgss);

        await CambiarAsync(new CrearTipoDocumentoCommand($"Certificado {d.TenantId:N}", null, false, 6,
                AmbitoAplicacion.Trabajador, RequisitoDocumental.No, NaturalezaJuridica.RequisitoCliente,
                null, null, null, null, null, [d.Centro.Id]), "TipoDocumento.CentroNoEncontrado",
            async (s, c) => await new CrearTipoDocumentoCommandHandler(new TipoDocumentoRepository(s.Db),
                new TipoDocumentoCentroRepository(s.Db), s.Db, s.Alcance, s.Db, s.Usuario, s.Alcance).Handle(c, default),
            async () =>
            {
                await using var s = Abrir(d);
                return await s.Db.TiposDocumentoCentros.CountAsync(x => x.CentroId == d.Centro.Id);
            }, 0, 1);

        await CambiarAsync(new GuardarAccesoPlataformaCaeCommand(clienteEmpresarial, d.Empresa.Id, "i2", null),
            "AccesoPlataformaCae.NoEncontrado",
            (s, c) => new GuardarAccesoPlataformaCaeCommandHandler(s.Db,
                new PlataformaCaeClienteEmpresarialRepository(s.Db), s.Alcance, s.Usuario).Handle(c, default),
            async () =>
            {
                await using var s = Abrir(d);
                // El usuario se guarda cifrado y cada cifrado es distinto: se compara ya descifrado, no en SQL.
                var usuarios = await s.Db.AccesosPlataformaCaeEmpresa.Where(x =>
                    x.ClienteEmpresarialId == clienteEmpresarial && x.EmpresaId == d.Empresa.Id)
                    .Select(x => x.Usuario).ToListAsync();
                return usuarios is ["i2"];
            }, false, true);

        await CambiarAsync(new EliminarClienteCommand(propia.ClienteEmpresarialSinActividad.Id), "Cliente.NoEncontrado",
            async (s, c) => await new EliminarClienteCommandHandler(new EmpresaRepository(s.Db), s.Alcance, s.Db, s.Usuario,
                await LimiteI2Async(s), s.Alcance).Handle(c, default),
            async () => (await ReleerAsync(d, _ => propia.ClienteEmpresarialSinActividad)).EstaEliminado, false, true);

        await CambiarAsync(new ActualizarLecturaIaClienteCommand(clienteEmpresarial, tipo, false),
            "LecturaIa.ClienteNoEncontrado",
            (s, c) => new ActualizarLecturaIaClienteCommandHandler(new ConfiguracionIaDocumentoClienteRepository(s.Db),
                s.Db, s.Db, s.Db, s.Alcance).Handle(c, default),
            async () =>
            {
                await using var s = Abrir(d);
                return await s.Db.ConfiguracionesIaDocumentoCliente.AnyAsync(x =>
                    x.ClienteId == clienteEmpresarial && x.TipoDocumentoId == tipo && !x.Activa);
            }, false, true);

        await CambiarAsync(new EstablecerToleranciaClienteEmpresarialCommand(clienteEmpresarial, tipo, 3),
            "ToleranciaCliente.ClienteNoEncontrado",
            (s, c) => new EstablecerToleranciaClienteEmpresarialCommandHandler(
                new ToleranciaDocumentoClienteEmpresarialRepository(s.Db), s.Db, s.Db, s.Alcance, s.Db).Handle(c, default),
            async () =>
            {
                await using var s = Abrir(d);
                return await s.Db.ToleranciasDocumentoClienteEmpresarial.Where(x =>
                    x.ClienteEmpresarialId == clienteEmpresarial && x.TipoDocumentoId == tipo)
                    .Select(x => x.ToleranciaDias).SingleOrDefaultAsync();
            }, 0, 3);

        await CambiarAsync(new CrearTarifaClienteCommand(clienteEmpresarial, ConceptoFacturable.AltaCentro, 5m),
            "TarifaCliente.ClienteNoEncontrado",
            async (s, c) => await new CrearTarifaClienteCommandHandler(new TarifaClienteRepository(s.Db),
                s.Db, s.Usuario, s.Db).Handle(c, default),
            async () =>
            {
                await using var s = Abrir(d);
                return await s.Db.TarifasCliente.Where(x => x.ClienteId == clienteEmpresarial &&
                    x.Concepto == ConceptoFacturable.AltaCentro).Select(x => x.PrecioUnitario).SingleOrDefaultAsync();
            }, 0m, 5m);

        await CambiarAsync(new RegistrarSolicitudDerechoInteresadoCommand(TipoDerechoInteresado.Acceso,
                CanalEntradaSolicitudDerecho.Presencial, hoy, "Ana", d.Trabajador.Id, null), "Trabajador.NoEncontrado",
            async (s, c) => await new RegistrarSolicitudDerechoInteresadoCommandHandler(
                new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(d.UsuarioId)), new TrabajadorRepository(s.Db),
                s.Alcance, new SolicitudDerechoInteresadoRepository(s.Db), s.Db, TimeProvider.System).Handle(c, default),
            async () =>
            {
                await using var s = Abrir(d);
                return await s.Db.SolicitudesDerechoInteresado.CountAsync(x => x.TrabajadorId == d.Trabajador.Id);
            }, 0, 1);

        await CambiarAsync(new QuitarRequisitoEventoCommand(propia.Evento.Id, tipo), "Proyecto.NoEncontrado",
            (s, c) => new QuitarRequisitoEventoCommandHandler(new ProyectoRepository(s.Db),
                new ProyectoRequisitoRepository(s.Db), s.Alcance, s.Db).Handle(c, default),
            async () =>
            {
                await using var s = Abrir(d);
                return await s.Db.ProyectosRequisitos.AnyAsync(x => x.ProyectoId == propia.Evento.Id && x.TipoDocumentoId == tipo);
            }, true, false);

        async Task<EstadoSolicitudPurga> EstadoAsync() => (await ReleerAsync(d, _ => propia.Purga)).Estado;
        await CambiarAsync(new ProgramarPurgaCommand(propia.Purga.Id, hoy.AddDays(10)), "SolicitudPurga.NoEncontrada",
            (s, c) => new ProgramarPurgaCommandHandler(new SolicitudPurgaRepository(s.Db),
                Options.Create(new RetencionDatosOptions { Activa = true }), s.Usuario, s.Db).Handle(c, default),
            EstadoAsync, EstadoSolicitudPurga.PendienteDeRevision, EstadoSolicitudPurga.Programada);
        await CambiarAsync(new CancelarPurgaCommand(propia.Purga.Id, "Cancelación I2"), "SolicitudPurga.NoEncontrada",
            (s, c) => new CancelarPurgaCommandHandler(new SolicitudPurgaRepository(s.Db), s.Usuario, s.Db)
                .Handle(c, default), EstadoAsync, EstadoSolicitudPurga.Programada, EstadoSolicitudPurga.Cancelada);

        await CambiarAsync(new RegistrarRespuestaCertificacionTgssCommand(
                propia.Pendiente.Id, ResultadoCertificacionTgss.SinDescubiertos, hoy), "CertificacionTgss.NoEncontrada",
            (s, c) => new RegistrarRespuestaCertificacionTgssCommandHandler(new SolicitudCertificacionTgssRepository(s.Db),
                s.Alcance, s.Usuario, new AlmacenamientoConPdfMinimoFalso(), s.Db).Handle(c, default),
            async () => (await ReleerAsync(d, _ => propia.Pendiente)).RespuestaRegistradaPorUsuarioId,
            (Guid?)null, d.UsuarioId);

        await CambiarAsync(new MarcarNotificacionLeidaCommand(propia.Aviso.Id), "Notificacion.NoEncontrada",
            (s, c) => new MarcarNotificacionLeidaCommandHandler(new NotificacionUsuarioRepository(s.Db), s.Db, s.Usuario)
                .Handle(c, default),
            async () => (await ReleerAsync(d, _ => propia.Aviso)).Leida, false, true);

        await CambiarAsync(new BorrarCredencialAccesoEmpresaContrasenaCommand(d.Empresa.Id), "Empresa.NoEncontrada",
            (s, c) => new BorrarCredencialAccesoEmpresaContrasenaCommandHandler(new EmpresaRepository(s.Db),
                new CredencialAccesoEmpresaRepository(s.Db), s.Alcance, s.Db).Handle(c, default),
            async () =>
            {
                await using var s = Abrir(d);
                var fila = await new CredencialAccesoEmpresaRepository(s.Db).ObtenerPorEmpresaAsync(d.Empresa.Id);
                return fila!.Contrasena is not null;
            }, true, false);

        var empresa = d.EmpresaSubcontratada;
        await CambiarAsync(new GuardarCredencialAccesoSubcontrataCommand(empresa.Id, null, null, "segundo", null),
            "Subcontrata.NoEncontrada",
            (s, c) => new GuardarCredencialAccesoSubcontrataCommandHandler(new EmpresaRepository(s.Db),
                new CredencialAccesoSubcontrataRepository(s.Db), s.Alcance, s.Db).Handle(c, default),
            async () =>
            {
                await using var s = Abrir(d);
                var fila = await new CredencialAccesoSubcontrataRepository(s.Db).ObtenerPorSubcontrataAsync(empresa.Id);
                return fila!.Usuario!;
            }, "primero", "segundo");

        await CambiarAsync(new CambiarNivelServicioSubcontrataCommand(empresa.Id, NivelServicioSubcontrata.Supervisada,
                empresa.Version), "Subcontrata.NoEncontrada",
            (s, c) => new CambiarNivelServicioSubcontrataCommandHandler(new EmpresaRepository(s.Db), s.Alcance, s.Db)
                .Handle(c, default),
            async () => (await ReleerAsync(d, _ => empresa)).NivelServicio!,
            NivelServicioSubcontrata.Gestionada.ToString(), NivelServicioSubcontrata.Supervisada.ToString());

        var canal = propia.Canal;
        await CambiarAsync(new EditarCanalGestionCommand(canal.Id, "Actualizado", null, null, "i2@example.test",
                null, null, Version: canal.Version), "CanalGestion.NoEncontrado",
            (s, c) => new EditarCanalGestionCommandHandler(new CanalGestionDocumentalRepository(s.Db), s.Alcance, s.Db,
                new AcreditacionesDelCanalService(s.Db, new AcreditacionDocumentoPlataformaRepository(s.Db)), s.Db)
                .Handle(c, default),
            async () => (await ReleerAsync(d, _ => canal)).EtiquetaProposito, "Inicial", "Actualizado");

        await CambiarAsync(new MarcarCanalGestionPrincipalCommand(canal.Id), "CanalGestion.NoEncontrado",
            (s, c) => new MarcarCanalGestionPrincipalCommandHandler(new CanalGestionDocumentalRepository(s.Db),
                s.Alcance, s.Db, new TransaccionDeComando(s.Db)).Handle(c, default),
            async () => (await ReleerAsync(d, _ => canal)).EsPrincipal, false, true);

        await CambiarAsync(new EliminarCanalGestionCommand(canal.Id), "CanalGestion.NoEncontrado",
            (s, c) => new EliminarCanalGestionCommandHandler(new CanalGestionDocumentalRepository(s.Db), s.Alcance,
                s.Db, s.Usuario).Handle(c, default),
            async () => (await ReleerAsync(d, _ => canal)).EstaEliminado, false, true);

        var incidencia = propia.Incidencia;
        await CambiarAsync(new EditarIncidenciaCommand(incidencia.Id, null, TipoIncidencia.Accidente,
                GravedadIncidencia.Leve, hoy, "Actualizada", incidencia.Version), "Incidencia.NoEncontrada",
            (s, c) => new EditarIncidenciaCommandHandler(new IncidenciaRepository(s.Db), s.Db, s.Alcance, s.Db)
                .Handle(c, default),
            async () => (await ReleerAsync(d, _ => incidencia)).Descripcion, "Inicial", "Actualizada");

        var baja = new EliminarIncidenciasCommand([incidencia.Id]);
        foreach (var lado in new[] { otro, d })
        {
            await using var s = Abrir(lado);
            var resultado = await new EliminarIncidenciasCommandHandler(new IncidenciaRepository(s.Db), s.Db,
                s.Usuario, s.Alcance).Handle(baja, default);
            var permitido = lado.TenantId == d.TenantId;
            resultado.EsExitoso.Should().BeTrue();
            resultado.Valor.Eliminados.Should().Be(permitido ? 1 : 0);
            resultado.Valor.Errores.Should().HaveCount(permitido ? 0 : 1);
            (await ReleerAsync(d, _ => incidencia)).EstaEliminado.Should().Be(permitido);
        }
        verificadas.Add(baja.GetType());

        await CambiarAsync(new EliminarMacroCommand(propia.Macro.Id, d.UsuarioId), "MacroRespuesta.NoEncontrada",
            (s, c) => new EliminarMacroCommandHandler(new MacroRespuestaRepository(s.Db), s.Alcance, s.Db)
                .Handle(c, default),
            async () => (await ReleerAsync(d, _ => propia.Macro)).EstaEliminado, false, true);

        await CambiarAsync(new ConfirmarIntencionConversacionCommand(propia.Intencion.ConversacionId,
                IntencionCae.CoordinacionAcceso), "Conversacion.NoEncontrada",
            (s, c) => new ConfirmarIntencionConversacionCommandHandler(new ConversacionRepository(s.Db),
                new IntencionConversacionRepository(s.Db), s.Alcance, s.Db).Handle(c, default),
            async () => (await ReleerAsync(d, _ => propia.Intencion)).IntencionActual,
            IntencionCae.Otras, IntencionCae.CoordinacionAcceso);

        var proyecto = propia.Proyecto;
        await CambiarAsync(new ActualizarProyectoCommand(proyecto.Id, "Actualizado", null, null, proyecto.Version),
            "Proyecto.NoEncontrado",
            (s, c) => new ActualizarProyectoCommandHandler(new ProyectoRepository(s.Db), s.Alcance, s.Db)
                .Handle(c, default),
            async () => (await ReleerAsync(d, _ => proyecto)).Nombre, "Inicial", "Actualizado");

        await CambiarAsync(new EliminarProyectoCommand(proyecto.Id), "Proyecto.NoEncontrado",
            (s, c) => new EliminarProyectoCommandHandler(new ProyectoRepository(s.Db), s.Alcance, s.Db, s.Usuario)
                .Handle(c, default),
            async () => (await ReleerAsync(d, _ => proyecto)).EstaEliminado, false, true);

        var alta = new CrearProyectoCommand(d.Centro.ClienteId, d.Centro.Id, "Obra I2", hoy, null, null);
        await CambiarAsync(alta, "Proyecto.CentroNoEncontrado",
            async (s, c) => await new CrearProyectoCommandHandler(new ProyectoRepository(s.Db), s.Db, s.Alcance,
                s.Db, s.Db, s.Db, new ProyectoRequisitoRepository(s.Db), s.Db).Handle(c, default),
            async () =>
            {
                await using var s = Abrir(d);
                return await s.Db.Proyectos.CountAsync(p => p.CentroId == d.Centro.Id && p.Nombre == alta.Nombre);
            }, 0, 1);

        var visita = propia.Visita;
        await CambiarAsync(new QuitarTrabajadorDeVisitaCommand(visita.Id, d.Trabajador.Id, visita.Version),
            "Visita.NoEncontrada",
            (s, c) => new QuitarTrabajadorDeVisitaCommandHandler(new VisitaRepository(s.Db),
                new VisitaTrabajadorRepository(s.Db), EvaluadorI2(s), s.Db,
                NullLogger<QuitarTrabajadorDeVisitaCommandHandler>.Instance, s.Alcance).Handle(c, default),
            async () =>
            {
                await using var s = Abrir(d);
                return await s.Db.VisitasTrabajadores.AnyAsync(v => v.VisitaId == visita.Id && v.TrabajadorId == d.Trabajador.Id);
            }, true, false);

        await LotesI2Async(propia, otro, verificadas);
        var cancelada = await ReleerAsync(d, _ => visita);
        await CambiarAsync(new ReactivarVisitaCommand(visita.Id, cancelada.Version), "Visita.NoEncontrada",
            (s, c) => new ReactivarVisitaCommandHandler(new VisitaRepository(s.Db), s.Db, s.Alcance,
                EvaluadorI2(s), NullLogger<ReactivarVisitaCommandHandler>.Instance).Handle(c, default),
            async () => (await ReleerAsync(d, _ => visita)).EstaCancelada, true, false);

        // El envío salió antes de renovar el Documento. Solo se puede dejar una nota en la acreditación anterior.
        await using (var s = Abrir(d))
        {
            var anterior = await s.Db.Documentos.AsTracking().SingleAsync(x => x.Id == acreditacion.DocumentoId);
            var nuevo = anterior.NuevoDelMismoTitular(hoy, VigenciaDocumento.NoCaduca, $"{d.TenantId:N}/renovado.pdf",
                null, AutorVersionDocumento.Persona(d.UsuarioId, d.UsuarioId));
            s.Db.Documentos.Add(nuevo);
            anterior.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
            await s.Db.SaveChangesAsync();
        }

        var sustituida = await ReleerAsync(d, _ => acreditacion);
        var envio = new ConfirmarSubidaDesdeExtensionCommand(sustituida.Id, sustituida.Version, $"app.{propia.Dominio}");
        await using (var s = Abrir(d))
        {
            var rechazo = await Extension(s).Handle(envio, default);
            rechazo.EsFallido.Should().BeTrue();
            rechazo.Error.Codigo.Should().Be(DocumentoEnHistorial.Codigo);
        }

        await CambiarAsync(new RegistrarEnvioDeVersionSustituidaCommand(envio), "Acreditacion.NoEncontrada",
            async (s, c) =>
            {
                var resultado = await Extension(s).Handle(c, default);
                if (resultado.EsExitoso)
                    resultado.Valor.Should().BeTrue();
                return resultado;
            },
            async () =>
            {
                await using var s = Abrir(d);
                var fila = await new AcreditacionDocumentoPlataformaRepository(s.Db).ObtenerPorIdAsync(sustituida.Id);
                fila!.Estado.Should().Be(EstadoAcreditacion.PendienteDeSubir);
                return fila.CambiosEstado.Count(c => c.Nota == AcreditacionDocumentoPlataforma.NotaEnvioDeVersionSustituida);
            }, 0, 1);
    }
}
