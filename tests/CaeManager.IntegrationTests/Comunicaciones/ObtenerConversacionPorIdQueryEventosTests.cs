using CaeManager.Application.Comunicaciones.Matching;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.DependencyInjection;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Reclamaciones;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Comunicaciones;

/// <summary>Project-Hydra-Negocio/tecnico/docs/COMUNICACIONES.md § 12.3/§ 16.7 — eventos del sistema mezclados con los mensajes del hilo.</summary>
public class ObtenerConversacionPorIdQueryEventosTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_visita_del_historial_solo_identifica_el_centro_y_sus_fechas_si_es_visible(bool centroVisible)
    {
        Guid conversacionId, visitaId, clienteId, centroId;
        DateTime estadoDesdeUtc;
        await using (var contexto = CrearContexto())
        {
            var cliente = Empresa.CrearComoCliente("Cliente Timeline S.L.", "B10380194", false, null, null);
            var empresa = new Empresa("Empresa Timeline S.L.", "B10380186");
            contexto.Empresas.Add(cliente);
            contexto.Empresas.Add(empresa);
            await contexto.SaveChangesAsync();
            clienteId = cliente.Id;

            var centro = new Centro(cliente.Id, empresa.Id, "Centro Timeline");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();
            centroId = centro.Id;

            var conversacion = new Conversacion("Coordinación de visita");
            conversacion.AsignarCliente(cliente.Id);
            contexto.Conversaciones.Add(conversacion);
            await contexto.SaveChangesAsync();
            conversacionId = conversacion.Id;

            var visita = new Visita(centro.Id, new DateOnly(2026, 8, 17), new DateOnly(2026, 8, 17), null, OrigenVisita.Correo);
            contexto.Visitas.Add(visita);
            await contexto.SaveChangesAsync();
            visitaId = visita.Id;

            contexto.EventosConversacion.Add(new EventoConversacion(conversacionId, TipoEventoConversacion.VisitaCreada, visitaId, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
            estadoDesdeUtc = conversacion.EstadoDesdeUtc;
        }

        await using var lectura = CrearContexto();
        var handler = Handler(lectura, new AlcanceDatosServiceFalso(clienteIds: [clienteId], centroIds: centroVisible ? [centroId] : []));

        var detalle = await handler.Handle(new ObtenerConversacionPorIdQuery(conversacionId), CancellationToken.None);

        detalle.Should().NotBeNull();
        detalle!.NumeroTicket.Should().Be(1);
        detalle.Eventos.Should().ContainSingle();
        var evento = detalle.Eventos[0];
        evento.Tipo.Should().Be(TipoEventoConversacion.VisitaCreada);
        evento.ReferenciaId.Should().Be(centroVisible ? visitaId : null);
        if (centroVisible)
            evento.Descripcion.Should().Contain("Centro Timeline").And.Contain("17/08/2026");
        else
            evento.Descripcion.Should().Be("Se ha creado una visita a partir de esta conversación.");

        detalle.EstadoDesdeUtc.Should().BeCloseTo(estadoDesdeUtc, TimeSpan.FromMilliseconds(1));
        VisitaDelHiloDto[] visitasEsperadas = centroVisible
            ? [new(visitaId, "Centro Timeline", new DateOnly(2026, 8, 17), new DateOnly(2026, 8, 17), centroId)]
            : [];
        detalle.Visitas.Should().Equal(visitasEsperadas);

        await using (var contexto = CrearContexto())
        {
            (await contexto.Visitas.SingleAsync(v => v.Id == visitaId)).Cancelar(DateTime.UtcNow, null);
            await contexto.SaveChangesAsync();
        }
        await using var trasCancelar = CrearContexto();
        var sinVisita = await Handler(trasCancelar, new AlcanceDatosServiceFalso(clienteIds: [clienteId], centroIds: [centroId]))
            .Handle(new ObtenerConversacionPorIdQuery(conversacionId), CancellationToken.None);
        sinVisita!.Visitas.Should().BeEmpty("una Visita cancelada no es «en qué estamos»");
        sinVisita.Eventos.Should().ContainSingle("el historial la conserva");
    }

    [Fact]
    public async Task El_aviso_de_archivos_sin_guardar_sigue_a_su_correo_a_la_conversacion_vinculada()
    {
        var origen = new Conversacion("Origen");
        var destino = new Conversacion("Destino");
        var correo = origen.AgregarMensaje(
            DireccionMensaje.Entrante, CanalConversacion.Correo, "contacto@ejemplo.es", "Hola", DateTime.UtcNow, "msg-1");
        await using (var contexto = CrearContexto())
        {
            contexto.AddRange(origen, destino);
            contexto.EventosConversacion.Add(
                new EventoConversacion(origen.Id, TipoEventoConversacion.AdjuntosSinGuardar, correo.Id, correo.FechaUtc));
            await contexto.SaveChangesAsync();
        }

        await ComprobarAsync(enOrigen: 1, enDestino: 0);
        await using (var contexto = CrearContexto())
        {
            await contexto.Mensajes.Where(m => m.Id == correo.Id)
                .ExecuteUpdateAsync(m => m.SetProperty(x => x.ConversacionId, destino.Id));
        }

        await ComprobarAsync(enOrigen: 0, enDestino: 1);

        async Task ComprobarAsync(int enOrigen, int enDestino)
        {
            await using var lectura = CrearContexto();
            foreach (var (id, avisos) in new[] { (origen.Id, enOrigen), (destino.Id, enDestino) })
                (await Handler(lectura, new AlcanceDatosServiceFalso()).Handle(new ObtenerConversacionPorIdQuery(id), CancellationToken.None))!
                    .Eventos.Count(e => e.Tipo == TipoEventoConversacion.AdjuntosSinGuardar).Should().Be(avisos);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_documento_actualizado_solo_entrega_su_id_tipo_titular_y_vencimiento_si_es_legible(bool documentoLegible)
    {
        Guid conversacionId, documentoId, clienteId, trabajadorId;
        await using (var contexto = CrearContexto())
        {
            var cliente = Empresa.CrearComoCliente("Cliente Timeline Documento S.L.", "B10380194", false, null, null);
            var empresa = new Empresa("Empresa Timeline Documento S.L.", "B10380186");
            contexto.Empresas.Add(cliente);
            contexto.Empresas.Add(empresa);
            await contexto.SaveChangesAsync();
            clienteId = cliente.Id;

            var trabajador = Trabajador.DeEmpresa(empresa.Id, "Elena", "Soto", "11223344B");
            var tipoDocumento = new TipoDocumento("Certificado de formación", 12, true, 1, AmbitoAplicacion.Trabajador);
            contexto.Trabajadores.Add(trabajador);
            contexto.TiposDocumento.Add(tipoDocumento);
            await contexto.SaveChangesAsync();
            trabajadorId = trabajador.Id;

            var conversacion = new Conversacion("Documentación recibida");
            conversacion.AsignarCliente(cliente.Id);
            contexto.Conversaciones.Add(conversacion);
            await contexto.SaveChangesAsync();
            conversacionId = conversacion.Id;

            var documento = Documento.DeTrabajador(trabajador.Id, tipoDocumento.Id, new DateOnly(2026, 8, 1), VigenciaDocumento.VenceEl(new DateOnly(2027, 8, 1)));
            contexto.Documentos.Add(documento);
            await contexto.SaveChangesAsync();
            documentoId = documento.Id;

            contexto.EventosConversacion.Add(new EventoConversacion(conversacionId, TipoEventoConversacion.DocumentoActualizado, documentoId, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }

        await using var lectura = CrearContexto();
        var handler = Handler(lectura,
            new AlcanceDatosServiceFalso(clienteIds: [clienteId], trabajadorIds: documentoLegible ? [trabajadorId] : []));

        var detalle = await handler.Handle(new ObtenerConversacionPorIdQuery(conversacionId), CancellationToken.None);

        detalle.Should().NotBeNull();
        detalle!.Eventos.Should().ContainSingle();
        var evento = detalle.Eventos[0];
        evento.Tipo.Should().Be(TipoEventoConversacion.DocumentoActualizado);
        evento.ReferenciaId.Should().Be(documentoLegible ? documentoId : null);
        if (documentoLegible)
        {
            evento.Descripcion.Should().Contain("Certificado de formación").And.Contain("Elena Soto");
            var citado = detalle.DocumentosCitados.Should().ContainSingle().Which;
            citado.Should().Be(new DocumentoCitadoDetalleDto(documentoId, "Certificado de formación", "Elena Soto",
                new DateOnly(2027, 8, 1), NivelConfianzaDocumentoCitado.Confirmado));
        }
        else
        {
            evento.Descripcion.Should().Be("Se ha actualizado un documento a partir de esta conversación.");
            detalle.DocumentosCitados.Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_reclamacion_cita_los_documentos_legibles_y_solo_describe_el_total_si_el_lote_es_visible(bool loteVisible)
    {
        Guid conversacionId, reclamacionId, clienteId, primerTrabajadorId, segundoTrabajadorId, primerDocumentoId, segundoDocumentoId;
        await using (var contexto = CrearContexto())
        {
            var cliente = Empresa.CrearComoCliente("Cliente Timeline Reclamación S.L.", "B10380186", false, null, null);
            var empresa = new Empresa("Empresa Timeline Reclamación S.L.", "B10380194");
            contexto.Empresas.Add(cliente);
            contexto.Empresas.Add(empresa);
            await contexto.SaveChangesAsync();
            clienteId = cliente.Id;

            var primerTrabajador = Trabajador.DeEmpresa(empresa.Id, "Marco", "Rivas", "11223344B");
            var segundoTrabajador = Trabajador.DeEmpresa(empresa.Id, "Inés", "Soto", "21223344W");
            var tipoDocumento = new TipoDocumento("Reconocimiento médico", 12, true, 1, AmbitoAplicacion.Trabajador);
            contexto.Trabajadores.AddRange(primerTrabajador, segundoTrabajador);
            contexto.TiposDocumento.Add(tipoDocumento);
            await contexto.SaveChangesAsync();
            primerTrabajadorId = primerTrabajador.Id;
            segundoTrabajadorId = segundoTrabajador.Id;

            var primero = Documento.DeTrabajador(primerTrabajador.Id, tipoDocumento.Id, new DateOnly(2026, 1, 1), VigenciaDocumento.VenceEl(new DateOnly(2026, 9, 1)));
            var segundo = Documento.DeTrabajador(segundoTrabajador.Id, tipoDocumento.Id, new DateOnly(2026, 1, 1), VigenciaDocumento.VenceEl(new DateOnly(2026, 10, 1)));
            contexto.Documentos.AddRange(primero, segundo);
            primerDocumentoId = primero.Id;
            segundoDocumentoId = segundo.Id;

            var conversacion = new Conversacion("Documentación pendiente", cliente.Id);
            contexto.Conversaciones.Add(conversacion);
            await contexto.SaveChangesAsync();
            conversacionId = conversacion.Id;

            var reclamacion = ReclamacionDocumental.ParaCliente(
                cliente.Id, Guid.NewGuid(), "portal@cliente.local", DateTime.UtcNow, [primero.Id, segundo.Id], conversacionId);
            contexto.ReclamacionesDocumentales.Add(reclamacion);
            await contexto.SaveChangesAsync();
            reclamacionId = reclamacion.Id;

            contexto.EventosConversacion.Add(new EventoConversacion(
                conversacionId, TipoEventoConversacion.ReclamacionEnviada, reclamacionId, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }

        await using var lectura = CrearContexto();
        var handler = Handler(lectura, new AlcanceDatosServiceFalso(clienteIds: [clienteId],
            trabajadorIds: loteVisible ? [primerTrabajadorId, segundoTrabajadorId] : [primerTrabajadorId]));

        var detalle = await handler.Handle(new ObtenerConversacionPorIdQuery(conversacionId), CancellationToken.None);

        detalle.Should().NotBeNull();
        var evento = detalle!.Eventos.Should().ContainSingle().Which;
        evento.Tipo.Should().Be(TipoEventoConversacion.ReclamacionEnviada);
        evento.ReferenciaId.Should().Be(reclamacionId);
        evento.Descripcion.Should().Be(loteVisible
            ? "Se reclamaron 2 documentos pendientes por esta conversación."
            : "Se envió una reclamación documental por esta conversación.");
        Guid?[] documentosEsperados = loteVisible ? [primerDocumentoId, segundoDocumentoId] : [primerDocumentoId];
        detalle.DocumentosCitados.Select(c => c.DocumentoId).Should().BeEquivalentTo(documentosEsperados);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_linea_de_un_documento_faltante_solo_se_cuenta_si_su_trabajador_es_visible(bool trabajadorVisible)
    {
        Guid conversacionId, reclamacionId, clienteId, titularDocumentoId, trabajadorDelFaltanteId;
        await using (var contexto = CrearContexto())
        {
            var cliente = Empresa.CrearComoCliente("Cliente Timeline Falta S.L.", "B10380186", false, null, null);
            var empresa = new Empresa("Empresa Timeline Falta S.L.", "B10380194");
            contexto.Empresas.AddRange(cliente, empresa);
            await contexto.SaveChangesAsync();
            clienteId = cliente.Id;

            var trabajador = Trabajador.DeEmpresa(empresa.Id, "Marco", "Rivas", "11223344B");
            var trabajadorDelFaltante = Trabajador.DeEmpresa(empresa.Id, "Inés", "Soto", "21223344W");
            var tipoDocumento = new TipoDocumento("Reconocimiento médico", 12, true, 1, AmbitoAplicacion.Trabajador, requerido: RequisitoDocumental.Si);
            contexto.Trabajadores.AddRange(trabajador, trabajadorDelFaltante);
            contexto.TiposDocumento.Add(tipoDocumento);
            await contexto.SaveChangesAsync();
            titularDocumentoId = trabajador.Id;
            trabajadorDelFaltanteId = trabajadorDelFaltante.Id;

            var vence = Documento.DeTrabajador(trabajador.Id, tipoDocumento.Id, new DateOnly(2026, 1, 1), VigenciaDocumento.VenceEl(new DateOnly(2026, 9, 1)));
            contexto.Documentos.Add(vence);

            var conversacion = new Conversacion("Documentación pendiente", cliente.Id);
            contexto.Conversaciones.Add(conversacion);
            await contexto.SaveChangesAsync();
            conversacionId = conversacion.Id;

            var reclamacion = ReclamacionDocumental.ParaCliente(
                cliente.Id, Guid.NewGuid(), "portal@cliente.local", DateTime.UtcNow, [vence.Id], conversacionId,
                documentosQueFaltan: [new DocumentoQueFaltaPedido(tipoDocumento.Id, trabajadorDelFaltante.Id)]);
            contexto.ReclamacionesDocumentales.Add(reclamacion);
            await contexto.SaveChangesAsync();
            reclamacionId = reclamacion.Id;

            contexto.EventosConversacion.Add(new EventoConversacion(
                conversacionId, TipoEventoConversacion.ReclamacionEnviada, reclamacionId, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }

        await using var lectura = CrearContexto();
        var handler = Handler(lectura, new AlcanceDatosServiceFalso(clienteIds: [clienteId], trabajadorIds: trabajadorVisible
            ? [titularDocumentoId, trabajadorDelFaltanteId]
            : [titularDocumentoId]));

        var detalle = await handler.Handle(new ObtenerConversacionPorIdQuery(conversacionId), CancellationToken.None);

        detalle.Should().NotBeNull();
        detalle!.Eventos.Should().ContainSingle().Which.Descripcion
            .Should().Be(trabajadorVisible
                ? "Se reclamaron 2 documentos pendientes por esta conversación."
                : "Se envió una reclamación documental por esta conversación.");
        detalle.DocumentosCitados.Should().ContainSingle();
    }

    [Fact]
    public async Task El_reparto_de_adjuntos_no_llega_al_timeline_del_rol_Cliente_de_portal()
    {
        Guid conversacionId, clienteId;
        await using (var contexto = CrearContexto())
        {
            var cliente = Empresa.CrearComoCliente("Cliente Timeline Reparto S.L.", "B10380202", false, null, null);
            contexto.Empresas.Add(cliente);
            var conversacion = new Conversacion("Documentación recibida", cliente.Id);
            contexto.Conversaciones.Add(conversacion);
            contexto.EventosConversacion.AddRange(
                new EventoConversacion(conversacion.Id, TipoEventoConversacion.AdjuntoRechazado, Guid.NewGuid(), DateTime.UtcNow),
                new EventoConversacion(conversacion.Id, TipoEventoConversacion.AdjuntoDescartado, Guid.NewGuid(), DateTime.UtcNow),
                new EventoConversacion(conversacion.Id, TipoEventoConversacion.AdjuntoReabierto, Guid.NewGuid(), DateTime.UtcNow),
                new EventoConversacion(conversacion.Id, TipoEventoConversacion.AdjuntoDividido, Guid.NewGuid(), DateTime.UtcNow));
            await contexto.SaveChangesAsync();
            conversacionId = conversacion.Id;
            clienteId = cliente.Id;
        }

        await using var lectura = CrearContexto();
        var alcance = new AlcanceDatosServiceFalso(clienteIds: [clienteId]);

        var interna = await Handler(lectura, alcance).Handle(new ObtenerConversacionPorIdQuery(conversacionId), CancellationToken.None);
        var portal = await Handler(lectura, alcance, "Cliente").Handle(new ObtenerConversacionPorIdQuery(conversacionId), CancellationToken.None);

        interna!.Eventos.Should().HaveCount(4);
        portal.Should().NotBeNull();
        portal!.Eventos.Should().BeEmpty();
    }

    private static ObtenerConversacionPorIdQueryHandler Handler(
        CaeManagerDbContext contexto, AlcanceDatosServiceFalso alcance, string rol = "GestorCae") =>
        new(contexto, contexto, contexto, contexto, contexto,
            ApplicationServiceCollectionExtensions.CrearLectorDocumentosLegibles(contexto, contexto, alcance),
            contexto, contexto, alcance, new GanssSanitizadorHtmlService(),
            new MotorCoincidenciaConversacionesService(new ConversacionRepository(contexto)), PoliticaNotaInternaPruebas.Con(rol),
            LecturaConVisibilidadPruebas.Sobre(contexto));

    private CaeManagerDbContext CrearContexto()
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;

        return new CaeManagerDbContext(options, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), tenantActual);
    }
}
