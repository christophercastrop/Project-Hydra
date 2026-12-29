using CaeManager.Application.Comunicaciones.Matching;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversaciones;
using CaeManager.Application.Comunicaciones.Queries.ObtenerSugerenciaVisitaCorreo;
using CaeManager.Application.DependencyInjection;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Proyectos;
using CaeManager.Domain.Reclamaciones;
using CaeManager.Domain.Subcontratas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Comunicaciones;

/// <summary>
/// "Documentos citados" del panel de contexto (ver DocumentoCitadoDetalleDto): tres niveles de
/// certeza calculados en cada lectura, ninguno persistido — Confirmado (EventoConversacion),
/// CandidatoIA (DetalleSugerenciaGestionCorreo pendiente) y DelPropietario (fallback por
/// Trabajador/Empresa participante).
/// </summary>
public class ObtenerConversacionPorIdQueryDocumentosCitadosTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task Nivel_confirmado_incluye_el_documento_del_evento_DocumentoActualizado_aunque_se_haya_sustituido()
    {
        Guid conversacionId, documentoId;
        await using (var contexto = CrearContexto())
        {
            var cliente = Empresa.CrearComoCliente("Cliente Citados Confirmado S.L.", "B10380202", esCritico: false, notas: null, ejecutivoUsuarioId: null);
            var empresa = new Empresa("Empresa Citados Confirmado S.L.", "B12345674");
            contexto.Empresas.Add(cliente);
            contexto.Empresas.Add(empresa);
            await contexto.SaveChangesAsync();

            var trabajador = Trabajador.DeEmpresa(empresa.Id, "Nuria", "Prado", "21223344W");
            var tipoDocumento = new TipoDocumento("Apto médico", 12, true, 1, AmbitoAplicacion.Trabajador);
            contexto.Trabajadores.Add(trabajador);
            contexto.TiposDocumento.Add(tipoDocumento);
            await contexto.SaveChangesAsync();

            var conversacion = new Conversacion("Documentación recibida — confirmado");
            conversacion.AsignarCliente(cliente.Id);
            contexto.Conversaciones.Add(conversacion);
            await contexto.SaveChangesAsync();
            conversacionId = conversacion.Id;

            var documento = Documento.DeTrabajador(trabajador.Id, tipoDocumento.Id, new DateOnly(2026, 8, 1), VigenciaDocumento.VenceEl(new DateOnly(2027, 8, 1)));
            contexto.Documentos.Add(documento);
            await contexto.SaveChangesAsync();
            var renovado = Documento.DeTrabajador(trabajador.Id, tipoDocumento.Id, documento.FechaEmision, VigenciaDocumento.VenceEl(new DateOnly(2028, 8, 1)));
            contexto.Documentos.Add(renovado);
            documento.SustituirPor(renovado, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
            documentoId = documento.Id;

            contexto.EventosConversacion.Add(new EventoConversacion(conversacionId, TipoEventoConversacion.DocumentoActualizado, documentoId, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }

        var detalle = await EjecutarAsync(conversacionId);

        var citado = detalle.DocumentosCitados.Should().ContainSingle().Which;
        citado.DocumentoId.Should().Be(documentoId);
        citado.Nivel.Should().Be(NivelConfianzaDocumentoCitado.Confirmado);
        citado.TipoDocumentoNombre.Should().Be("Apto médico");
        citado.PropietarioNombre.Should().Be("Nuria Prado");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_cita_y_el_evento_de_un_documento_de_proyecto_respetan_la_cartera_del_cliente_empresarial(bool proyectoVisible)
    {
        await using var contexto = CrearContexto();
        var clienteEmpresarialDelHilo = Empresa.CrearComoCliente("Cliente empresarial del hilo", "B10000016", false, null, null);
        var clienteEmpresarialDelProyecto = Empresa.CrearComoCliente("Cliente empresarial del proyecto", "B10000024", false, null, null);
        var empresaContratista = new Empresa("Empresa contratista", "B12345674");
        contexto.Empresas.AddRange(clienteEmpresarialDelHilo, clienteEmpresarialDelProyecto, empresaContratista);
        await contexto.SaveChangesAsync();

        var centro = new Centro(clienteEmpresarialDelProyecto.Id, empresaContratista.Id, "Nave del proyecto");
        var tipo = new TipoDocumento("Acta de recepción de obra", 12, true, 1, AmbitoAplicacion.Proyecto);
        var conversacion = new Conversacion("Documentación recibida", clienteEmpresarialDelHilo.Id);
        contexto.Centros.Add(centro);
        contexto.TiposDocumento.Add(tipo);
        contexto.Conversaciones.Add(conversacion);
        await contexto.SaveChangesAsync();

        var fecha = new DateOnly(2026, 8, 1);
        var proyecto = Proyecto.Crear(clienteEmpresarialDelProyecto.Id, centro.Id, "Obra citada", fecha, null, null);
        var documento = Documento.DeProyecto(proyecto.Id, tipo.Id, fecha, VigenciaDocumento.NoCaduca);
        contexto.Proyectos.Add(proyecto);
        contexto.Documentos.Add(documento);
        contexto.EventosConversacion.Add(new EventoConversacion(
            conversacion.Id, TipoEventoConversacion.DocumentoActualizado, documento.Id, DateTime.UtcNow));
        await contexto.SaveChangesAsync();

        var alcance = new AlcanceDatosServiceFalso(clienteIds: proyectoVisible
            ? [clienteEmpresarialDelHilo.Id, clienteEmpresarialDelProyecto.Id]
            : [clienteEmpresarialDelHilo.Id]);
        var detalle = await EjecutarAsync(conversacion.Id, alcance);

        var evento = detalle.Eventos.Should().ContainSingle(e => e.Tipo == TipoEventoConversacion.DocumentoActualizado).Which;
        if (proyectoVisible)
        {
            var cita = detalle.DocumentosCitados.Should().ContainSingle().Which;
            cita.DocumentoId.Should().Be(documento.Id);
            cita.Nivel.Should().Be(NivelConfianzaDocumentoCitado.Confirmado);
            evento.ReferenciaId.Should().Be(documento.Id);
            evento.Descripcion.Should().Contain(tipo.Nombre);
        }
        else
        {
            detalle.DocumentosCitados.Should().BeEmpty();
            evento.ReferenciaId.Should().BeNull();
            evento.Descripcion.Should().Be("Se ha actualizado un documento a partir de esta conversación.");
        }
    }

    [Fact]
    public async Task Nivel_confirmado_incluye_los_documentos_de_una_reclamacion_enviada()
    {
        Guid conversacionId, primeroId, segundoId;
        await using (var contexto = CrearContexto())
        {
            var cliente = Empresa.CrearComoCliente("Cliente Citados Reclamación S.L.", "B10000016", esCritico: false, notas: null, ejecutivoUsuarioId: null);
            var empresa = new Empresa("Empresa Citados Reclamación S.L.", "B10000024");
            contexto.Empresas.Add(cliente);
            contexto.Empresas.Add(empresa);
            await contexto.SaveChangesAsync();

            var trabajador = Trabajador.DeEmpresa(empresa.Id, "Iker", "Solano", "31223344Q");
            var tipoDocumento = new TipoDocumento("Reconocimiento médico", 12, true, 1, AmbitoAplicacion.Trabajador);
            contexto.Trabajadores.Add(trabajador);
            contexto.TiposDocumento.Add(tipoDocumento);
            await contexto.SaveChangesAsync();

            var primero = Documento.DeTrabajador(trabajador.Id, tipoDocumento.Id, new DateOnly(2026, 1, 1), VigenciaDocumento.VenceEl(new DateOnly(2026, 9, 1)));
            var segundo = Documento.DeTrabajador(trabajador.Id, tipoDocumento.Id, new DateOnly(2026, 1, 1), VigenciaDocumento.VenceEl(new DateOnly(2026, 10, 1)));
            contexto.Documentos.AddRange(primero, segundo);

            var conversacion = new Conversacion("Documentación pendiente — reclamación", cliente.Id);
            contexto.Conversaciones.Add(conversacion);
            await contexto.SaveChangesAsync();
            conversacionId = conversacion.Id;
            primeroId = primero.Id;
            segundoId = segundo.Id;

            var reclamacion = ReclamacionDocumental.ParaCliente(
                cliente.Id, Guid.NewGuid(), "portal@cliente.local", DateTime.UtcNow, [primero.Id, segundo.Id], conversacionId);
            contexto.ReclamacionesDocumentales.Add(reclamacion);
            await contexto.SaveChangesAsync();

            contexto.EventosConversacion.Add(new EventoConversacion(
                conversacionId, TipoEventoConversacion.ReclamacionEnviada, reclamacion.Id, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }

        var detalle = await EjecutarAsync(conversacionId);

        detalle.DocumentosCitados.Should().HaveCount(2);
        detalle.DocumentosCitados.Select(d => d.DocumentoId).Should().BeEquivalentTo([primeroId, segundoId]);
        detalle.DocumentosCitados.Should().OnlyContain(d => d.Nivel == NivelConfianzaDocumentoCitado.Confirmado);
    }

    [Fact]
    public async Task Nivel_candidato_ia_sale_de_una_sugerencia_de_gestion_pendiente_sin_documento_concreto()
    {
        Guid conversacionId;
        await using (var contexto = CrearContexto())
        {
            var cliente = Empresa.CrearComoCliente("Cliente Citados Candidato S.L.", "B20000014", esCritico: false, notas: null, ejecutivoUsuarioId: null);
            var empresa = new Empresa("Empresa Citados Candidato S.L.", "B20000022");
            contexto.Empresas.Add(cliente);
            contexto.Empresas.Add(empresa);
            await contexto.SaveChangesAsync();

            var trabajador = Trabajador.DeEmpresa(empresa.Id, "Sara", "Nieto", "41223344F");
            var tipoDocumento = new TipoDocumento("Formación PRL", 12, true, 1, AmbitoAplicacion.Trabajador);
            contexto.Trabajadores.Add(trabajador);
            contexto.TiposDocumento.Add(tipoDocumento);
            await contexto.SaveChangesAsync();

            var conversacion = new Conversacion("Correo con posible renovación");
            conversacion.AsignarCliente(cliente.Id);
            contexto.Conversaciones.Add(conversacion);
            await contexto.SaveChangesAsync();
            conversacionId = conversacion.Id;

            var mensaje = new Mensaje(conversacionId, DireccionMensaje.Entrante, CanalConversacion.Correo, "cliente@empresa.local", "Adjunto la formación PRL de Sara.", DateTime.UtcNow);
            contexto.Mensajes.Add(mensaje);
            await contexto.SaveChangesAsync();

            var sugerencia = new SugerenciaGestionCorreo(mensaje.Id, "Posible formación PRL de Sara Nieto.", 80);
            sugerencia.AgregarDetalle(trabajador.Id, tipoDocumento.Id, confianzaTrabajador: 85, confianzaTipoDocumento: 75);
            contexto.SugerenciasGestionCorreo.Add(sugerencia);
            await contexto.SaveChangesAsync();
        }

        var detalle = await EjecutarAsync(conversacionId);

        var citado = detalle.DocumentosCitados.Should().ContainSingle().Which;
        citado.DocumentoId.Should().BeNull();
        citado.Nivel.Should().Be(NivelConfianzaDocumentoCitado.CandidatoIA);
        citado.TipoDocumentoNombre.Should().Be("Formación PRL");
        citado.PropietarioNombre.Should().Be("Sara Nieto");
    }

    [Fact]
    public async Task Nivel_del_propietario_lista_documentos_del_trabajador_participante_y_excluye_los_ya_confirmados()
    {
        Guid conversacionId, documentoConfirmadoId, documentoPropietarioId;
        await using (var contexto = CrearContexto())
        {
            var cliente = Empresa.CrearComoCliente("Cliente Citados Propietario S.L.", "B87654323", esCritico: false, notas: null, ejecutivoUsuarioId: null);
            var empresa = new Empresa("Empresa Citados Propietario S.L.", "B50000017");
            contexto.Empresas.Add(cliente);
            contexto.Empresas.Add(empresa);
            await contexto.SaveChangesAsync();

            var trabajador = Trabajador.DeEmpresa(empresa.Id, "Bruno", "Alcaraz", "51223344K");
            var tipoDocumentoConfirmado = new TipoDocumento("Apto médico", 12, true, 1, AmbitoAplicacion.Trabajador);
            var tipoDocumentoPropietario = new TipoDocumento("EPI entregado", 12, true, 2, AmbitoAplicacion.Trabajador);
            contexto.Trabajadores.Add(trabajador);
            contexto.TiposDocumento.AddRange(tipoDocumentoConfirmado, tipoDocumentoPropietario);
            await contexto.SaveChangesAsync();

            var documentoConfirmado = Documento.DeTrabajador(trabajador.Id, tipoDocumentoConfirmado.Id, new DateOnly(2026, 8, 1), VigenciaDocumento.VenceEl(new DateOnly(2027, 8, 1)));
            var documentoPropietario = Documento.DeTrabajador(trabajador.Id, tipoDocumentoPropietario.Id, new DateOnly(2026, 1, 1), VigenciaDocumento.VenceEl(new DateOnly(2026, 12, 1)));
            contexto.Documentos.AddRange(documentoConfirmado, documentoPropietario);

            var conversacion = new Conversacion("Hilo con trabajador participante");
            conversacion.AsignarCliente(cliente.Id);
            contexto.Conversaciones.Add(conversacion);
            await contexto.SaveChangesAsync();
            conversacionId = conversacion.Id;
            documentoConfirmadoId = documentoConfirmado.Id;
            documentoPropietarioId = documentoPropietario.Id;

            contexto.EventosConversacion.Add(new EventoConversacion(
                conversacionId, TipoEventoConversacion.DocumentoActualizado, documentoConfirmado.Id, DateTime.UtcNow));
            contexto.ParticipantesConversacion.Add(new ParticipanteConversacion(
                conversacionId, "bruno@empresa.local", RolParticipante.De, TipoParticipanteOrigen.Trabajador, trabajador.Id));
            await contexto.SaveChangesAsync();
        }

        var detalle = await EjecutarAsync(conversacionId);

        detalle.DocumentosCitados.Should().HaveCount(2);
        detalle.DocumentosCitados.Should().Contain(d => d.DocumentoId == documentoConfirmadoId && d.Nivel == NivelConfianzaDocumentoCitado.Confirmado);
        detalle.DocumentosCitados.Should().Contain(d => d.DocumentoId == documentoPropietarioId && d.Nivel == NivelConfianzaDocumentoCitado.DelPropietario);
    }

    [Fact]
    public async Task El_limite_de_cinco_documentos_de_titulares_se_aplica_despues_de_comprobar_su_legibilidad()
    {
        await using var contexto = CrearContexto();
        var cliente = Empresa.CrearComoCliente("Cliente con hilo visible", "B10000016", false, null, null);
        var empresaVisible = new Empresa("Empresa visible", "B10000024");
        var empresaRestringida = new Empresa("Empresa restringida", "B20000022");
        var tipo = new TipoDocumento("Documento de empresa", 12, true, 1, AmbitoAplicacion.Empresa);
        contexto.Empresas.AddRange(cliente, empresaVisible, empresaRestringida);
        contexto.TiposDocumento.Add(tipo);
        await contexto.SaveChangesAsync();

        var conversacion = new Conversacion("Hilo con dos Empresas participantes", cliente.Id);
        conversacion.AgregarParticipante("visible@empresa.test", RolParticipante.De, TipoParticipanteOrigen.Empresa, empresaVisible.Id);
        conversacion.AgregarParticipante("restringida@empresa.test", RolParticipante.Cc, TipoParticipanteOrigen.Empresa, empresaRestringida.Id);
        contexto.Conversaciones.Add(conversacion);
        await contexto.SaveChangesAsync();

        var emision = new DateOnly(2026, 1, 1);
        var documentosRestringidos = Enumerable.Range(1, 5).Select(i => Documento.DeEmpresa(
            empresaRestringida.Id, tipo.Id, emision, VigenciaDocumento.VenceEl(emision.AddDays(i)))).ToList();
        var documentosVisibles = Enumerable.Range(6, 6).Select(i => Documento.DeEmpresa(
            empresaVisible.Id, tipo.Id, emision, VigenciaDocumento.VenceEl(emision.AddDays(i)))).ToList();
        contexto.Documentos.AddRange(documentosRestringidos.Concat(documentosVisibles));
        await contexto.SaveChangesAsync();

        var acotado = await EjecutarAsync(conversacion.Id, new AlcanceDatosServiceFalso(
            clienteIds: [cliente.Id], empresaIds: [empresaVisible.Id]));
        acotado.DocumentosCitados.Select(c => c.DocumentoId).Should().Equal(documentosVisibles.Take(5).Select(d => (Guid?)d.Id));
        acotado.DocumentosCitados.Should().OnlyContain(c => c.Nivel == NivelConfianzaDocumentoCitado.DelPropietario);

        var ambosTitulares = await EjecutarAsync(conversacion.Id, new AlcanceDatosServiceFalso(
            clienteIds: [cliente.Id], empresaIds: [empresaVisible.Id, empresaRestringida.Id]));
        ambosTitulares.DocumentosCitados.Select(c => c.DocumentoId).Should().Equal(documentosRestringidos.Select(d => (Guid?)d.Id));
    }

    [Fact]
    public async Task Las_referencias_de_Empresa_y_Subcontrata_exigen_cartera_de_gestion_y_las_citas_conservan_su_legibilidad()
    {
        await using var contexto = CrearContexto();
        var clienteEmpresarial = Empresa.CrearComoCliente("Cliente empresarial del hilo", "B10000016", false, null, null);
        var empresa = new Empresa("Empresa participante", "B10000024");
        var subcontrata = Empresa.CrearComoSubcontrata("Subcontrata participante", null, NivelServicioSubcontrata.Gestionada.ToString());
        var tipo = new TipoDocumento("Documento de Empresa", 12, true, 1, AmbitoAplicacion.Empresa);
        contexto.Empresas.AddRange(clienteEmpresarial, empresa, subcontrata);
        contexto.TiposDocumento.Add(tipo);
        await contexto.SaveChangesAsync();

        var conversacion = new Conversacion("Hilo con Empresa y Subcontrata", clienteEmpresarial.Id);
        var participanteEmpresa = conversacion.AgregarParticipante("empresa@ejemplo.test", RolParticipante.De, TipoParticipanteOrigen.Empresa, empresa.Id);
        var participanteSubcontrata = conversacion.AgregarParticipante("subcontrata@ejemplo.test", RolParticipante.Cc, TipoParticipanteOrigen.Subcontrata, subcontrata.Id);
        var documento = Documento.DeEmpresa(empresa.Id, tipo.Id, new DateOnly(2026, 1, 1), VigenciaDocumento.VenceEl(new DateOnly(2027, 1, 1)));
        contexto.Conversaciones.Add(conversacion);
        contexto.Documentos.Add(documento);
        await contexto.SaveChangesAsync();

        var acotado = await EjecutarAsync(conversacion.Id, new AlcanceDatosServiceFalso(clienteIds: [clienteEmpresarial.Id],
            empresaIds: [empresa.Id], empresaIdsParaGestion: [], subcontrataIds: [subcontrata.Id], subcontrataIdsParaGestion: []));
        acotado.Participantes.Should().ContainSingle(p => p.Id == participanteEmpresa.Id).Which.EntidadRelacionadaId.Should().BeNull();
        acotado.Participantes.Should().ContainSingle(p => p.Id == participanteSubcontrata.Id).Which.EntidadRelacionadaId.Should().BeNull();
        acotado.DocumentosCitados.Should().ContainSingle().Which.DocumentoId.Should().Be(documento.Id);

        var completo = await EjecutarAsync(conversacion.Id, new AlcanceDatosServiceFalso(clienteIds: [clienteEmpresarial.Id],
            empresaIds: [empresa.Id], subcontrataIds: [subcontrata.Id]));
        completo.Participantes.Should().ContainSingle(p => p.Id == participanteEmpresa.Id).Which.EntidadRelacionadaId.Should().Be(empresa.Id);
        completo.Participantes.Should().ContainSingle(p => p.Id == participanteSubcontrata.Id).Which.EntidadRelacionadaId.Should().Be(subcontrata.Id);
    }

    [Fact]
    public async Task La_fila_y_el_detalle_coinciden_al_recortar_sugerencias_por_cartera()
    {
        await using var contexto = CrearContexto();
        var clienteEmpresarial = Empresa.CrearComoCliente("Cliente empresarial del hilo", "B10000016", false, null, null);
        var empresa = new Empresa("Empresa empleadora", "B10000024");
        var centro = new Centro(clienteEmpresarial.Id, empresa.Id, "Nave Sur");
        var otroCentro = new Centro(clienteEmpresarial.Id, empresa.Id, "Nave Norte");
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Iker", "Solano", "31223344Q");
        var otroTrabajador = Trabajador.DeEmpresa(empresa.Id, "Nuria", "Prado", "21223344W");
        var tipo = new TipoDocumento("Formación PRL", 12, true, 1, AmbitoAplicacion.Trabajador);
        contexto.Empresas.AddRange(clienteEmpresarial, empresa);
        contexto.Centros.AddRange(centro, otroCentro);
        contexto.Trabajadores.AddRange(trabajador, otroTrabajador);
        contexto.TiposDocumento.Add(tipo);
        await contexto.SaveChangesAsync();

        var ahora = DateTime.UtcNow;
        Mensaje CrearHilo(string asunto)
        {
            var hilo = new Conversacion(asunto, clienteEmpresarial.Id);
            var mensaje = hilo.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "correo@ejemplo.test", asunto, ahora);
            contexto.Conversaciones.Add(hilo);
            return mensaje;
        }

        var visita = CrearHilo("Solo una Visita");
        var repeticion = CrearHilo("Solo una repetición");
        var nueva = CrearHilo("Solo una Gestión nueva");
        var mixta = CrearHilo("Una repetición y una Gestión nueva");
        await contexto.SaveChangesAsync();

        var fechaVisita = new DateOnly(2026, 12, 8);
        contexto.SugerenciasVisitaCorreo.Add(new SugerenciaVisitaCorreo(visita.Id, centro.Id, fechaVisita, fechaVisita, "Visita a Nave Sur", 90, 90, 90));
        var sugerenciaRepetida = new SugerenciaGestionCorreo(repeticion.Id, "Formación de Iker", 80);
        var detalleRepetido = sugerenciaRepetida.AgregarDetalle(trabajador.Id, tipo.Id, 80, 80);
        var sugerenciaNueva = new SugerenciaGestionCorreo(nueva.Id, "Gestión nueva de Iker", 80);
        sugerenciaNueva.AgregarDetalle(trabajador.Id, tipo.Id, 80, 80);
        var sugerenciaMixta = new SugerenciaGestionCorreo(mixta.Id, "Formación de Nuria e Iker", 80);
        var detalleRepetidoVisible = sugerenciaMixta.AgregarDetalle(otroTrabajador.Id, tipo.Id, 80, 80);
        sugerenciaMixta.AgregarDetalle(trabajador.Id, tipo.Id, 80, 80);
        contexto.SugerenciasGestionCorreo.AddRange(sugerenciaRepetida, sugerenciaNueva, sugerenciaMixta);
        var emision = new DateOnly(2026, 1, 1);
        var documento = Documento.DeTrabajador(trabajador.Id, tipo.Id, emision, VigenciaDocumento.VenceEl(emision.AddMonths(6)));
        var otroDocumento = Documento.DeTrabajador(otroTrabajador.Id, tipo.Id, emision, VigenciaDocumento.VenceEl(emision.AddMonths(6)));
        contexto.Documentos.AddRange(documento, otroDocumento);
        await contexto.SaveChangesAsync();

        var reclamacion = ReclamacionDocumental.ParaCliente(clienteEmpresarial.Id, Guid.NewGuid(), "portal@ejemplo.test",
            ahora, [documento.Id, otroDocumento.Id], repeticion.ConversacionId);
        contexto.ReclamacionesDocumentales.Add(reclamacion);
        await contexto.SaveChangesAsync();
        contexto.ClasificacionesRuidoDetalleGestion.AddRange(
            new ClasificacionRuidoDetalleGestion(detalleRepetido.Id, reclamacion.Documentos.Single(d => d.DocumentoId == documento.Id).Id),
            new ClasificacionRuidoDetalleGestion(detalleRepetidoVisible.Id, reclamacion.Documentos.Single(d => d.DocumentoId == otroDocumento.Id).Id));
        await contexto.SaveChangesAsync();

        async Task ComprobarAsync(AlcanceDatosServiceFalso alcance, bool ampliado)
        {
            await using var lectura = CrearContexto();
            var handler = new ObtenerConversacionesQueryHandler(lectura, lectura, lectura, lectura, lectura, lectura, alcance,
                new CurrentUserServiceFalso(rol: "GestorCae"), new TenantActualAmbiental { TenantId = _tenant }, LecturaConVisibilidadPruebas.Sobre(lectura));
            var resultado = await handler.Handle(new(), CancellationToken.None);
            var filas = resultado.Elementos.ToDictionary(f => f.Id);
            filas.Should().HaveCount(4);

            var visitaDetalle = (await EjecutarAsync(visita.ConversacionId, alcance)).Mensajes.Should().ContainSingle().Which;
            (visitaDetalle.SugerenciaVisita is not null).Should().Be(ampliado);
            filas[visita.ConversacionId].AccionPorAprobar.Should().Be(ampliado);

            var repeticionDetalle = (await EjecutarAsync(repeticion.ConversacionId, alcance)).Mensajes.Should().ContainSingle().Which;
            repeticionDetalle.SugerenciasGestion.Should().HaveCount(ampliado ? 1 : 0);
            repeticionDetalle.TieneSoloRepeticionesPendientes.Should().Be(ampliado);
            filas[repeticion.ConversacionId].MensajesRuido.Should().Be(ampliado ? 1 : 0);
            filas[repeticion.ConversacionId].AccionPorAprobar.Should().BeFalse();

            var nuevaDetalle = (await EjecutarAsync(nueva.ConversacionId, alcance)).Mensajes.Should().ContainSingle().Which;
            nuevaDetalle.SugerenciasGestion.Should().HaveCount(ampliado ? 1 : 0);
            filas[nueva.ConversacionId].AccionPorAprobar.Should().Be(ampliado);

            var mixtaDetalle = (await EjecutarAsync(mixta.ConversacionId, alcance)).Mensajes.Should().ContainSingle().Which;
            mixtaDetalle.SugerenciasGestion.Should().HaveCount(ampliado ? 2 : 1);
            mixtaDetalle.TieneSoloRepeticionesPendientes.Should().BeFalse();
            filas[mixta.ConversacionId].MensajesRuido.Should().Be(0);
            filas[mixta.ConversacionId].AccionPorAprobar.Should().Be(ampliado);
        }

        await ComprobarAsync(new AlcanceDatosServiceFalso(clienteIds: [clienteEmpresarial.Id], centroIds: [otroCentro.Id],
            trabajadorIds: [otroTrabajador.Id]), ampliado: false);
        await ComprobarAsync(new AlcanceDatosServiceFalso(clienteIds: [clienteEmpresarial.Id], centroIds: [otroCentro.Id, centro.Id],
            trabajadorIds: [trabajador.Id, otroTrabajador.Id]), ampliado: true);
    }

    [Fact]
    public async Task El_prellenado_de_Visita_devuelve_la_misma_ausencia_para_una_sugerencia_restringida_y_una_inexistente()
    {
        await using var contexto = CrearContexto();
        var clienteEmpresarial = Empresa.CrearComoCliente("Cliente empresarial del hilo", "B10000016", false, null, null);
        var empresa = new Empresa("Empresa empleadora", "B10000024");
        var centro = new Centro(clienteEmpresarial.Id, empresa.Id, "Nave Sur");
        var hilo = new Conversacion("Visita sugerida", clienteEmpresarial.Id);
        var mensaje = hilo.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "correo@ejemplo.test", "Propuesta", DateTime.UtcNow);
        contexto.Empresas.AddRange(clienteEmpresarial, empresa);
        contexto.Centros.Add(centro);
        contexto.Conversaciones.Add(hilo);
        await contexto.SaveChangesAsync();

        var inicio = new DateOnly(2026, 12, 8);
        var fin = inicio.AddDays(1);
        var sugerencia = new SugerenciaVisitaCorreo(mensaje.Id, centro.Id, inicio, fin, "Visita a Nave Sur", 90, 90, 90);
        contexto.SugerenciasVisitaCorreo.Add(sugerencia);
        await contexto.SaveChangesAsync();

        var acotado = new ObtenerSugerenciaVisitaCorreoQueryHandler(contexto,
            new AlcanceDatosServiceFalso(clienteIds: [clienteEmpresarial.Id], centroIds: []));
        var visible = new ObtenerSugerenciaVisitaCorreoQueryHandler(contexto,
            new AlcanceDatosServiceFalso(clienteIds: [clienteEmpresarial.Id], centroIds: [centro.Id]));
        (await acotado.Handle(new(Guid.NewGuid()), CancellationToken.None)).Should().BeNull();
        (await acotado.Handle(new(sugerencia.Id), CancellationToken.None)).Should().BeNull();
        (await visible.Handle(new(sugerencia.Id), CancellationToken.None)).Should().Be(
            new SugerenciaVisitaPrefillDto(sugerencia.Id, centro.Id, inicio, fin, sugerencia.Resumen, clienteEmpresarial.Id));
    }

    [Fact]
    public async Task El_hilo_visible_recorta_las_sugerencias_y_referencias_de_participantes_fuera_del_ambito_efectivo()
    {
        await using var contexto = CrearContexto();
        var cliente = Empresa.CrearComoCliente("Cliente del hilo", "B10000016", false, null, null);
        var empresa = new Empresa("Empresa empleadora", "B10000024");
        contexto.Empresas.AddRange(cliente, empresa);
        await contexto.SaveChangesAsync();

        var centroVisible = new Centro(cliente.Id, empresa.Id, "Nave Norte");
        var centroRestringido = new Centro(cliente.Id, empresa.Id, "Nave Sur");
        var trabajadorVisible = Trabajador.DeEmpresa(empresa.Id, "Nuria", "Prado", "21223344W");
        var trabajadorRestringido = Trabajador.DeEmpresa(empresa.Id, "Iker", "Solano", "31223344Q");
        var tipo = new TipoDocumento("Formación PRL", 12, true, 1, AmbitoAplicacion.Trabajador);
        contexto.Centros.AddRange(centroVisible, centroRestringido);
        contexto.Trabajadores.AddRange(trabajadorVisible, trabajadorRestringido);
        contexto.TiposDocumento.Add(tipo);
        await contexto.SaveChangesAsync();

        var conversacion = new Conversacion("Revisión de propuestas", cliente.Id);
        var participanteCentroVisible = conversacion.AgregarParticipante("norte@ejemplo.test", RolParticipante.Cc, TipoParticipanteOrigen.Centro, centroVisible.Id);
        var participanteCentroRestringido = conversacion.AgregarParticipante("sur@ejemplo.test", RolParticipante.Cc, TipoParticipanteOrigen.Centro, centroRestringido.Id);
        var participanteTrabajadorVisible = conversacion.AgregarParticipante("nuria@ejemplo.test", RolParticipante.De, TipoParticipanteOrigen.Trabajador, trabajadorVisible.Id);
        var participanteTrabajadorRestringido = conversacion.AgregarParticipante("iker@ejemplo.test", RolParticipante.Cc, TipoParticipanteOrigen.Trabajador, trabajadorRestringido.Id);
        contexto.Conversaciones.Add(conversacion);
        await contexto.SaveChangesAsync();

        var ahora = DateTime.UtcNow;
        var mensajeMixto = new Mensaje(conversacion.Id, DireccionMensaje.Entrante, CanalConversacion.Correo, "nuria@ejemplo.test", "Primer correo", ahora);
        var mensajeRestringido = new Mensaje(conversacion.Id, DireccionMensaje.Entrante, CanalConversacion.Correo, "iker@ejemplo.test", "Segundo correo", ahora.AddMinutes(1));
        contexto.Mensajes.AddRange(mensajeMixto, mensajeRestringido);
        await contexto.SaveChangesAsync();

        var fechaVisita = new DateOnly(2026, 12, 8);
        contexto.SugerenciasVisitaCorreo.AddRange(
            new SugerenciaVisitaCorreo(mensajeMixto.Id, centroVisible.Id, fechaVisita, fechaVisita, "Visita a Nave Norte", 90, 90, 90),
            new SugerenciaVisitaCorreo(mensajeRestringido.Id, centroRestringido.Id, fechaVisita, fechaVisita, "Visita a Nave Sur", 90, 90, 90));
        var mixta = new SugerenciaGestionCorreo(mensajeMixto.Id, "Formación de Nuria Prado e Iker Solano.", 80);
        mixta.AgregarDetalle(trabajadorVisible.Id, tipo.Id, 80, 80);
        mixta.AgregarDetalle(trabajadorRestringido.Id, tipo.Id, 80, 80).Resolver(ResolucionSugerencia.Descartada);
        var restringida = new SugerenciaGestionCorreo(mensajeRestringido.Id, "Formación de Iker Solano.", 80);
        var detalleRestringido = restringida.AgregarDetalle(trabajadorRestringido.Id, tipo.Id, 80, 80);
        contexto.SugerenciasGestionCorreo.AddRange(mixta, restringida);

        var documentoRestringido = Documento.DeTrabajador(trabajadorRestringido.Id, tipo.Id,
            new DateOnly(2026, 1, 1), VigenciaDocumento.VenceEl(new DateOnly(2026, 10, 1)));
        contexto.Documentos.Add(documentoRestringido);
        await contexto.SaveChangesAsync();
        var reclamacion = ReclamacionDocumental.ParaCliente(cliente.Id, Guid.NewGuid(), "portal@cliente.test",
            ahora, [documentoRestringido.Id], conversacion.Id);
        contexto.ReclamacionesDocumentales.Add(reclamacion);
        await contexto.SaveChangesAsync();
        contexto.ClasificacionesRuidoDetalleGestion.Add(new ClasificacionRuidoDetalleGestion(detalleRestringido.Id, reclamacion.Documentos.Single().Id));
        await contexto.SaveChangesAsync();

        var acotado = await EjecutarAsync(conversacion.Id, new AlcanceDatosServiceFalso(
            clienteIds: [cliente.Id], centroIds: [centroVisible.Id], trabajadorIds: [trabajadorVisible.Id]));
        var visible = acotado.Mensajes.Should().ContainSingle(m => m.Id == mensajeMixto.Id).Which;
        visible.SugerenciaVisita!.CentroId.Should().Be(centroVisible.Id);
        visible.SugerenciaVisita.CentroNombre.Should().Be("Nave Norte");
        var gestionVisible = visible.SugerenciasGestion.Should().ContainSingle().Which;
        gestionVisible.TrabajadorId.Should().Be(trabajadorVisible.Id);
        gestionVisible.TrabajadorNombre.Should().Be("Nuria Prado");
        gestionVisible.Resumen.Should().Be("Sugerencia de gestión pendiente.");
        var oculto = acotado.Mensajes.Should().ContainSingle(m => m.Id == mensajeRestringido.Id).Which;
        oculto.SugerenciaVisita.Should().BeNull();
        oculto.SugerenciasGestion.Should().BeEmpty();
        oculto.TieneSoloRepeticionesPendientes.Should().BeFalse();
        acotado.DocumentosCitados.Should().ContainSingle().Which.PropietarioNombre.Should().Be("Nuria Prado");
        var participantes = acotado.Participantes.ToDictionary(p => p.Id);
        participantes[participanteCentroVisible.Id].EntidadRelacionadaId.Should().Be(centroVisible.Id);
        participantes[participanteTrabajadorVisible.Id].EntidadRelacionadaId.Should().Be(trabajadorVisible.Id);
        participantes[participanteCentroRestringido.Id].EntidadRelacionadaId.Should().BeNull();
        participantes[participanteTrabajadorRestringido.Id].EntidadRelacionadaId.Should().BeNull();

        var completo = await EjecutarAsync(conversacion.Id, new AlcanceDatosServiceFalso(clienteIds: [cliente.Id],
            centroIds: [centroVisible.Id, centroRestringido.Id], trabajadorIds: [trabajadorVisible.Id, trabajadorRestringido.Id]));
        var antesOculto = completo.Mensajes.Should().ContainSingle(m => m.Id == mensajeRestringido.Id).Which;
        antesOculto.SugerenciaVisita!.CentroNombre.Should().Be("Nave Sur");
        antesOculto.SugerenciasGestion.Should().ContainSingle().Which.TrabajadorNombre.Should().Be("Iker Solano");
        antesOculto.TieneSoloRepeticionesPendientes.Should().BeTrue();
        completo.Mensajes.Should().ContainSingle(m => m.Id == mensajeMixto.Id).Which
            .SugerenciasGestion.Should().ContainSingle().Which.Resumen.Should().Be(mixta.Resumen);
        completo.DocumentosCitados.Should().Contain(c => c.PropietarioNombre == "Iker Solano");
        completo.DocumentosCitados.Should().Contain(c => c.DocumentoId == documentoRestringido.Id && c.Nivel == NivelConfianzaDocumentoCitado.DelPropietario);
        completo.Participantes.Should().Contain(p => p.Id == participanteCentroRestringido.Id && p.EntidadRelacionadaId == centroRestringido.Id);
        completo.Participantes.Should().Contain(p => p.Id == participanteTrabajadorRestringido.Id && p.EntidadRelacionadaId == trabajadorRestringido.Id);
    }

    private async Task<ConversacionDetalleDto> EjecutarAsync(Guid conversacionId, AlcanceDatosServiceFalso? alcance = null)
    {
        await using var lectura = CrearContexto();
        alcance ??= new AlcanceDatosServiceFalso();
        var handler = new ObtenerConversacionPorIdQueryHandler(
            lectura, lectura, lectura, lectura, lectura,
            ApplicationServiceCollectionExtensions.CrearLectorDocumentosLegibles(lectura, lectura, alcance),
            lectura, lectura, alcance, new GanssSanitizadorHtmlService(),
            new MotorCoincidenciaConversacionesService(new ConversacionRepository(lectura)), PoliticaNotaInternaPruebas.Con("GestorCae"),
            LecturaConVisibilidadPruebas.Sobre(lectura));

        var detalle = await handler.Handle(new ObtenerConversacionPorIdQuery(conversacionId), CancellationToken.None);
        detalle.Should().NotBeNull();
        return detalle!;
    }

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
