using CaeManager.Application.Blindaje42.Queries.ObtenerJustificanteCertificacionTgssParaDescarga;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Configuracion.Queries.ObtenerEstadoAutomatizaciones;
using CaeManager.Application.Documentos.Queries.ObtenerFirmaGuardadaUsuario;
using CaeManager.Application.Plantillas.Queries.ObtenerLoteGeneracionDocumentos;
using CaeManager.Application.Reportes.Queries;
using CaeManager.Application.Subcontratas.Queries.ObtenerEvidenciaVerificacionParaDescarga;
using CaeManager.Application.Tenants.Queries.ObtenerLogoTenant;
using CaeManager.Application.Visitas.Queries.ConvieneComprobarPaqueteDeVisita;
using CaeManager.Domain.AsistenteIa;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Blindaje42;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Incidencias;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Notificaciones;
using CaeManager.Domain.Plantillas;
using CaeManager.Domain.Proyectos;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Domain.Retencion;
using CaeManager.Domain.Subcontratas;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.IntegrationTests.MultiTenancy;

public partial class AislamientoG2Tests
{
    // G3 solo recibe tipos después de comprobar ambos sentidos. Cada fila conserva su propio Tenant.
    internal static async Task<HashSet<Type>> ComprobarDatosI2Async()
    {
        var baseI2 = new BaseAislamientoG2();
        await baseI2.InitializeAsync();
        try
        {
            var prueba = new AislamientoG2Tests(baseI2);
            await prueba.InitializeAsync();
            return await prueba.AmbosSentidosI2Async(baseI2.Cadena);
        }
        finally
        {
            await baseI2.DisposeAsync();
        }
    }

    private sealed record MuestraI2(Datos Datos, int Evaluados, SolicitudCertificacionTgss Solicitud,
        SolicitudCertificacionTgss Pendiente, VerificacionExternaSubcontrata Verificacion, LoteGeneracionDocumento Lote,
        FirmaGuardadaUsuario Firma, Incidencia Incidencia, NotificacionUsuario Aviso, CanalGestionDocumental Canal,
        Proyecto Proyecto, MacroRespuesta Macro, IntencionConversacion Intencion, Visita Visita,
        Proyecto Evento, SolicitudPurga Purga, Centro CentroSinActividad, Empresa ClienteEmpresarialSinActividad,
        Empresa ContraparteSinActividad, Empresa SubcontratadaSinActividad, TareaAsistente Tarea,
        AcreditacionDocumentoPlataforma Acreditacion, Guid CentroPortalId, string Dominio);

    private async Task<HashSet<Type>> AmbosSentidosI2Async(string cadena)
    {
        // La misma persona y el mismo trabajo automático en ambos lados. Filtrar solo por usuario o trabajo no basta.
        var a = await SembrarI2Async(cadena, _propios, 7);
        var b = await SembrarI2Async(cadena, _ajenos with { UsuarioId = _propios.UsuarioId }, 13);
        a.Datos.TenantId.Should().NotBe(b.Datos.TenantId);
        await using (var sesion = Abrir(a.Datos))
            await ComprobarRlsAsync(sesion, d => d.Empresa);
        var ida = await ConsultarI2Async(a, b);
        var vuelta = await ConsultarI2Async(b, a);
        await EscribirI2Async(a, b, ida);
        await EscribirI2Async(b, a, vuelta);
        ida.Should().NotBeEmpty().And.BeEquivalentTo(vuelta);
        await CopiasI2Async(ida);
        return ida;
    }

    private async Task<MuestraI2> SembrarI2Async(string cadena, Datos d, int evaluados)
    {
        var actual = new TenantActualAmbiental { TenantId = d.TenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(cadena)
            .AddInterceptors(new TenantSelladoInterceptor(actual)).Options;
        await using var db = new CaeManagerDbContext(opciones, _proteccion, actual);
        var hoy = DiaDeNegocio.Hoy();
        var ahora = DateTime.UtcNow;
        var tenant = await db.Tenants.SingleAsync(t => t.Id == d.TenantId);
        tenant.EstablecerLogo($"{tenant.Id:N}/logo.png", new string('a', Tenant.LongitudLogoVersion), ahora);
        var estado = new EstadoAutomatizacion(CatalogoAutomatizaciones.Trabajos.First().Id);
        estado.RegistrarEjecucion(ahora, true, elementosEvaluados: evaluados);
        var firma = new FirmaGuardadaUsuario(d.UsuarioId, $"{d.TenantId:N}/firma.png", ahora);
        var solicitud = new SolicitudCertificacionTgss(d.Empresa.Id, d.Centro.ClienteId, hoy, d.UsuarioId);
        solicitud.RegistrarRespuesta(ResultadoCertificacionTgss.SinDescubiertos, hoy, d.UsuarioId);
        solicitud.AdjuntarEvidencia($"{d.TenantId:N}/tgss.pdf", "tgss.pdf");
        var pendiente = new SolicitudCertificacionTgss(d.Empresa.Id, d.Centro.ClienteId, hoy, d.UsuarioId);
        var verificacion = new VerificacionExternaSubcontrata(d.EmpresaSubcontratada.Id, d.Centro.Id,
            d.Documento.TipoDocumentoId, hoy, ResultadoVerificacionExterna.Valido, d.UsuarioId);
        verificacion.AdjuntarEvidencia($"{d.TenantId:N}/externa.pdf", "externa.pdf");
        var plantilla = new PlantillaDocumento(OrigenPlantilla.Externa, "Ficha I2", AmbitoAplicacion.Trabajador,
            FormatoOrigenPlantilla.PdfVisual, d.Entrega.TipoDocumentoId);
        var version = new PlantillaDocumentoVersion(plantilla.Id, 1, "original.pdf", new string('a', 64));
        var lote = new LoteGeneracionDocumento(version.Id, 1, d.UsuarioId, ahora);
        var item = new ItemGeneracionDocumento(lote.Id, d.Trabajador.Id);
        var incidencia = new Incidencia(d.Centro.Id, null, TipoIncidencia.Accidente, GravedadIncidencia.Leve, hoy, "Inicial");
        var aviso = new NotificacionUsuario(d.UsuarioId, "Aviso I2", "Pendiente de lectura");
        var canal = CanalGestionDocumental.PorEmail(d.Centro.Id, "Inicial", "i2@example.test", null);
        var tarea = new TareaAsistente(d.UsuarioId, null, d.TenantId, TipoViaAccesoAuditoria.Normal, null, ahora);
        var proveedor = new ProveedorPlataformaCae($"prueba-{Guid.NewGuid():N}", $"Portal {d.TenantId:N}");
        var centroPortal = new Centro(d.Centro.ClienteId, d.Empresa.Id, "Centro con portal");
        var acceso = CanalGestionDocumental.DePlataforma(centroPortal.Id, "Portal", proveedor.Id, null, null, null);
        var acreditacion = new AcreditacionDocumentoPlataforma(d.Documento.Id, acceso.Id);
        var dominio = $"portal-{evaluados}.test";
        db.AddRange(tarea, proveedor, new DominioProveedorPlataformaCae(proveedor.Id, dominio),
            centroPortal, acceso, acreditacion);
        var proyecto = Proyecto.Crear(d.Centro.ClienteId, d.Centro.Id, "Inicial", hoy, null, null);
        var centroSinActividad = new Centro(d.Centro.ClienteId, d.Empresa.Id, "Almacén I2");
        var clienteEmpresarial = Empresa.CrearComoCliente("Servicios I2", "B10380392", false, null, null);
        var contraparte = Empresa.CrearComoContraparte("Taller I2", "B10380210");
        var subcontratada = Empresa.CrearComoSubcontrata("Instalación I2", null, NivelServicioSubcontrata.Gestionada.ToString());
        db.AddRange(centroSinActividad, clienteEmpresarial, contraparte, subcontratada,
            RelacionEmpresarial.Crear(d.Empresa.Id, d.Centro.ClienteId, ahora),
            new PlataformaCaeClienteEmpresarial(d.Centro.ClienteId, "Portal I2", null, null));
        var evento = Proyecto.Crear(d.Centro.ClienteId, d.Centro.Id, "Evento I2", hoy, hoy.AddDays(1), null, TipoProyecto.Evento);
        var purga = new SolicitudPurga(TipoDatoPurgable.TrabajadoresDadosDeBaja, 1, hoy.AddYears(-8));
        db.AddRange(evento, new ProyectoRequisito(evento.Id, d.Documento.TipoDocumentoId), purga);
        var macro = new MacroRespuesta("Aviso I2", "<p>Texto</p>", d.Centro.ClienteId);
        var conversacion = new Conversacion("Conversación I2", d.Centro.ClienteId);
        var mensaje = new Mensaje(conversacion.Id, DireccionMensaje.Entrante, CanalConversacion.Correo,
            "i2@example.test", "Entrada", ahora);
        var intencion = new IntencionConversacion(conversacion.Id, mensaje.Id, IntencionCae.Otras, ConfianzaIntencion.Alta);
        var visita = new Visita(d.Centro.Id, hoy.AddDays(1), hoy.AddDays(1), null, OrigenVisita.Correo);
        visita.RegistrarOrigenSolicitud(conversacion.Id, ahora);
        var segundo = Trabajador.DeEmpresa(d.Empresa.Id, "Juan", "Segundo", "00000001R");
        db.AddRange(macro, conversacion, mensaje, intencion, visita, segundo,
            new VisitaTrabajador(visita.Id, d.Trabajador.Id), new VisitaTrabajador(visita.Id, segundo.Id));
        db.AddRange(new CredencialAccesoEmpresa(d.Empresa.Id, null, null, "prueba", "valor-sintetico"),
            new CredencialAccesoSubcontrata(d.EmpresaSubcontratada.Id, null, null, "primero", null));
        db.AddRange(estado, firma, solicitud, pendiente, verificacion, plantilla, version, lote, item,
            incidencia, aviso, canal, proyecto);
        await db.SaveChangesAsync();
        return new(d, evaluados, solicitud, pendiente, verificacion, lote, firma, incidencia, aviso, canal,
            proyecto, macro, intencion, visita, evento, purga, centroSinActividad, clienteEmpresarial, contraparte,
            subcontratada, tarea, acreditacion, centroPortal.Id, dominio);
    }

    private async Task<HashSet<Type>> ConsultarI2Async(MuestraI2 propia, MuestraI2 ajena)
    {
        var d = propia.Datos;
        await using var s = Abrir(d);
        var db = s.Db;
        var verificadas = new HashSet<Type>();
        var paquete = new ConvieneComprobarPaqueteDeVisitaQueryHandler(new EstadoDelEnvioDeVisita(db, db, db), s.Alcance);
        (await paquete.Handle(new(ajena.Visita.Id), default)).Should().BeFalse();
        (await paquete.Handle(new(propia.Visita.Id), default)).Should().BeTrue();
        verificadas.Add(typeof(ConvieneComprobarPaqueteDeVisitaQuery));

        var registro = new RegistroAccesoDatoSensibleFalso();
        var tgss = new ObtenerJustificanteCertificacionTgssParaDescargaQueryHandler(
            new SolicitudCertificacionTgssRepository(db), s.Alcance, s.Usuario, registro);
        (await tgss.Handle(new(ajena.Solicitud.Id), default)).Should().BeNull();
        registro.Registrados.Should().BeEmpty();
        (await tgss.Handle(new(propia.Solicitud.Id), default))!.ArchivoRuta.Should().Be(propia.Solicitud.EvidenciaArchivoRuta);
        registro.Registrados.Should().ContainSingle().Which.EntidadId.Should().Be(propia.Solicitud.Id);
        verificadas.Add(typeof(ObtenerJustificanteCertificacionTgssParaDescargaQuery));

        var externa = new ObtenerEvidenciaVerificacionParaDescargaQueryHandler(db, s.Alcance);
        (await externa.Handle(new(ajena.Verificacion.Id), default)).Should().BeNull();
        (await externa.Handle(new(propia.Verificacion.Id), default))!.ArchivoRuta.Should().Be(propia.Verificacion.EvidenciaArchivoRuta);
        verificadas.Add(typeof(ObtenerEvidenciaVerificacionParaDescargaQuery));

        var lotes = new ObtenerLoteGeneracionDocumentosQueryHandler(db, db, db, db, s.Alcance);
        var rechazo = await lotes.Handle(new(ajena.Lote.Id), default);
        rechazo.EsFallido.Should().BeTrue();
        rechazo.Error.Codigo.Should().Be("Plantilla.LoteNoEncontrado");
        var lote = await lotes.Handle(new(propia.Lote.Id), default);
        lote.EsExitoso.Should().BeTrue();
        lote.Valor.LoteId.Should().Be(propia.Lote.Id);
        lote.Valor.Items.Should().ContainSingle().Which.TrabajadorId.Should().Be(d.Trabajador.Id);
        verificadas.Add(typeof(ObtenerLoteGeneracionDocumentosQuery));

        var logos = new ObtenerLogoTenantQueryHandler(new SinSesionPrivilegiada(), s.Usuario, db, db);
        (await logos.Handle(new(ajena.Datos.TenantId), default)).Should().BeNull();
        (await logos.Handle(new(d.TenantId), default))!.ArchivoClave.Should().Be($"{d.TenantId:N}/logo.png");
        verificadas.Add(typeof(ObtenerLogoTenantQuery));

        var firma = await new ObtenerFirmaGuardadaUsuarioQueryHandler(db, s.Usuario).Handle(new(), default);
        firma!.Id.Should().Be(propia.Firma.Id).And.NotBe(ajena.Firma.Id);
        firma.ImagenUrl.Should().Be(propia.Firma.ImagenUrl);
        verificadas.Add(typeof(ObtenerFirmaGuardadaUsuarioQuery));

        var estados = await new ObtenerEstadoAutomatizacionesQueryHandler(db).Handle(new(), default);
        estados.Single(e => e.Id == CatalogoAutomatizaciones.Trabajos.First().Id)
            .UltimosElementosEvaluados.Should().Be(propia.Evaluados);
        estados.Should().NotContain(e => e.UltimosElementosEvaluados == ajena.Evaluados);
        verificadas.Add(typeof(ObtenerEstadoAutomatizacionesQuery));

        var informe = await new GenerarInformeVigenciaQueryHandler(db, db, db, db, db, db, db, s.Alcance)
            .Handle(new(null, null, true), default);
        informe!.Filas.Select(f => f.DocumentoId).Should().Equal(d.Entrega.Id);
        verificadas.Add(typeof(GenerarInformeVigenciaQuery));
        return verificadas;
    }
}
