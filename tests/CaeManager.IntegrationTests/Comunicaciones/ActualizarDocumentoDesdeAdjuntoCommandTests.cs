using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.ActualizarDocumentoDesdeAdjunto;
using CaeManager.Application.Comunicaciones.Queries.ObtenerDocumentosARenovarDesdeAdjunto;
using CaeManager.Application.Documentos.Commands.CrearDocumento;
using CaeManager.Application.Documentos.Commands.RenovarDocumento;
using CaeManager.Application.Documentos.Eventos;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Subcontratas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Comunicaciones;

/// <summary>
/// Project-Hydra-Negocio/tecnico/docs/COMUNICACIONES.md § 12.7, paso 4 "Aplicar y registrar". No
/// reprueba Crear/RenovarDocumentoCommand (ya cubiertos por sus propios
/// tests) — aísla la lógica propia de este handler (crear-vs-renovar,
/// reutilización del ArchivoUrl del adjunto, publicación del evento) con un
/// <see cref="IMediator"/> mínimo, mismo patrón que
/// <c>PedirPrioridadValidacionCommandTests</c>.
/// </summary>
public class ActualizarDocumentoDesdeAdjuntoCommandTests : IAsyncLifetime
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
    public async Task Sin_documento_existente_crea_uno_nuevo_y_publica_el_evento()
    {
        var (contexto, adjuntoId, conversacionId, trabajadorId, tipoDocumentoId) = await SembrarEscenarioAsync();

        var mediatorFalso = new MediatorDocumentoFalso();
        var almacenamiento = AlmacenamientoConAdjuntoSembrado();
        var handler = Handler(contexto, mediatorFalso, almacenamiento);

        var comando = new ActualizarDocumentoDesdeAdjuntoCommand(
            adjuntoId, tipoDocumentoId, trabajadorId, null, new DateOnly(2026, 8, 1), null, "Comentario de prueba");

        var resultado = await handler.Handle(comando, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        mediatorFalso.ComandoCrearRecibido.Should().NotBeNull();
        var nuevoDocumentoId = mediatorFalso.ComandoCrearRecibido!.DocumentoIdReservado!.Value;
        resultado.Valor.Should().Be(nuevoDocumentoId);
        // Nunca la misma clave que el adjunto de origen (auditoría módulo 6,
        // hallazgo coordinado con el módulo 2): el Documento debe tener su
        // propia copia, con el mismo contenido.
        mediatorFalso.ComandoCrearRecibido!.ArchivoUrl.Should().NotBe("adjuntos/certificado.pdf");
        almacenamiento.Leer(mediatorFalso.ComandoCrearRecibido.ArchivoUrl).Should().Equal(ContenidoAdjuntoDePrueba);
        mediatorFalso.ComandoRenovarRecibido.Should().BeNull();
        mediatorFalso.Publicados.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new DocumentoActualizadoEvent(conversacionId, nuevoDocumentoId));

        // El adjunto llega ya asignado al guardado del alta: esa transición va en el mismo SaveChanges que el Documento.
        var adjunto = contexto.ChangeTracker.Entries<AdjuntoMensaje>().Single(e => e.Entity.Id == adjuntoId).Entity;
        adjunto.EstadoReparto.Should().Be(EstadoRepartoAdjunto.Asignado);
        adjunto.DocumentoId.Should().Be(nuevoDocumentoId);
        adjunto.DestinoTrabajadorId.Should().Be(trabajadorId);
        adjunto.TipoDocumentoPropuestoId.Should().Be(tipoDocumentoId);
    }

    [Fact]
    public async Task Un_general_y_un_especifico_del_mismo_trabajador_exigen_confirmar_antes_de_copiar()
    {
        var (contexto, adjuntoId, _, trabajadorId, tipo) = await SembrarEscenarioAsync();
        var emision = new DateOnly(2026, 7, 1);
        var general = Documento.DeTrabajador(trabajadorId, tipo, emision, VigenciaDocumento.NoCaduca);
        var especifico = Documento.DeTrabajador(trabajadorId, tipo, emision, VigenciaDocumento.NoCaduca,
            destinatario: new DestinatarioDocumento(Guid.NewGuid(), Guid.NewGuid()));
        contexto.Documentos.AddRange(general, especifico);
        await contexto.SaveChangesAsync();
        var mediador = new MediatorDocumentoFalso();
        var handler = Handler(contexto, mediador, AlmacenamientoConAdjuntoSembrado());
        var pedido = new ActualizarDocumentoDesdeAdjuntoCommand(adjuntoId, tipo, trabajadorId, null, emision, null, null);

        var rechazo = await handler.Handle(pedido, default);
        rechazo.Error.Codigo.Should().Be(ActualizarDocumentoDesdeAdjuntoCommandHandler.CodigoConflicto);
        mediador.ComandoRenovarRecibido.Should().BeNull();
        mediador.ComandoCrearRecibido.Should().BeNull();
        (await contexto.Documentos.CountAsync()).Should().Be(2);

        (await handler.Handle(pedido with { GeneralConfirmado = true }, default)).EsExitoso.Should().BeTrue();
        mediador.ComandoRenovarRecibido!.Id.Should().Be(general.Id);
        mediador.ComandoRenovarRecibido!.AdjuntoSinDestinoConfirmado.Should().BeFalse();
    }

    [Fact]
    public async Task Con_documento_existente_del_mismo_propietario_y_tipo_lo_renueva_en_vez_de_duplicar()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var (contexto, adjuntoId, conversacionId, trabajadorId, tipoDocumentoId) = await SembrarEscenarioAsync();

        var documentoExistente = Documento.DeTrabajador(trabajadorId, tipoDocumentoId, new DateOnly(2026, 7, 1), VigenciaDocumento.VenceEl(new DateOnly(2027, 7, 1)));
        contexto.Documentos.Add(documentoExistente);
        await contexto.SaveChangesAsync();

        var mediatorFalso = new MediatorDocumentoFalso();
        var almacenamiento = AlmacenamientoConAdjuntoSembrado();
        var handler = Handler(contexto, mediatorFalso, almacenamiento);

        var comando = new ActualizarDocumentoDesdeAdjuntoCommand(
            adjuntoId, tipoDocumentoId, trabajadorId, null, new DateOnly(2026, 8, 1), null, null);

        var resultado = await handler.Handle(comando, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        mediatorFalso.ComandoRenovarRecibido.Should().NotBeNull();
        // Renovar con archivo crea un Documento nuevo (D8): el Id que queda en uso es el reservado para él, no el del
        // operativo que se renovó.
        var documentoRenovadoId = mediatorFalso.ComandoRenovarRecibido!.DocumentoIdReservado!.Value;
        resultado.Valor.Should().Be(documentoRenovadoId);
        documentoRenovadoId.Should().NotBe(documentoExistente.Id);
        mediatorFalso.ComandoRenovarRecibido!.Id.Should().Be(documentoExistente.Id);
        mediatorFalso.ComandoRenovarRecibido.ArchivoUrl.Should().NotBe("adjuntos/certificado.pdf");
        almacenamiento.Leer(mediatorFalso.ComandoRenovarRecibido.ArchivoUrl).Should().Equal(ContenidoAdjuntoDePrueba);
        mediatorFalso.ComandoCrearRecibido.Should().BeNull();
        mediatorFalso.Publicados.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new DocumentoActualizadoEvent(conversacionId, documentoRenovadoId));
        contexto.ChangeTracker.Entries<AdjuntoMensaje>().Single(e => e.Entity.Id == adjuntoId).Entity.DocumentoId.Should().Be(documentoRenovadoId);
    }

    /// <summary>
    /// D6 contra PostgreSQL: con dos vigentes no guarda nada y las opciones son esas dos; con la elegida, renueva esa. El tercer
    /// Documento, vencido, ni se ofrece ni cuenta para la ambigüedad.
    /// </summary>
    [Fact]
    public async Task Con_dos_documentos_vigentes_ofrece_los_dos_y_renueva_el_elegido()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var (contexto, adjuntoId, _, trabajadorId, tipoDocumentoId) = await SembrarEscenarioAsync();
        await using var cierre = contexto;
        var hoy = DiaDeNegocio.Hoy();
        var antiguo = Documento.DeTrabajador(trabajadorId, tipoDocumentoId, hoy.AddDays(-200), VigenciaDocumento.VenceEl(hoy.AddDays(100)));
        var reciente = Documento.DeTrabajador(trabajadorId, tipoDocumentoId, hoy.AddDays(-100), VigenciaDocumento.NoCaduca);
        var vencido = Documento.DeTrabajador(trabajadorId, tipoDocumentoId, hoy.AddDays(-50), VigenciaDocumento.VenceEl(hoy.AddDays(-1)));
        contexto.Documentos.AddRange(antiguo, reciente, vencido);
        await contexto.SaveChangesAsync();
        var mediador = new MediatorDocumentoFalso();
        var almacenamiento = AlmacenamientoConAdjuntoSembrado();
        var comando = new ActualizarDocumentoDesdeAdjuntoCommand(
            adjuntoId, tipoDocumentoId, trabajadorId, null, new DateOnly(2026, 8, 1), null, null);

        var sinElegir = await Handler(contexto, mediador, almacenamiento).Handle(comando, CancellationToken.None);
        var opciones = await new ObtenerDocumentosARenovarDesdeAdjuntoQueryHandler(
                contexto, new AlcanceDatosServiceFalso(), new CurrentUserServiceFalso(Guid.NewGuid(), Roles.GestorCae), contexto)
            .Handle(new ObtenerDocumentosARenovarDesdeAdjuntoQuery(adjuntoId, tipoDocumentoId, trabajadorId, null), CancellationToken.None);

        sinElegir.EsFallido.Should().BeTrue();
        sinElegir.Error.Codigo.Should().Be(ActualizarDocumentoDesdeAdjuntoCommandHandler.CodigoVariosVigentes);
        mediador.ComandoRenovarRecibido.Should().BeNull();
        almacenamiento.Aperturas.Should().Be(0);
        opciones.Select(o => o.Id).Should().Equal(reciente.Id, antiguo.Id);

        var elegido = await Handler(contexto, mediador, almacenamiento)
            .Handle(comando with { DocumentoARenovarId = antiguo.Id }, CancellationToken.None);

        elegido.EsExitoso.Should().BeTrue();
        mediador.ComandoRenovarRecibido!.Id.Should().Be(antiguo.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Gestor_CAE_aplica_el_adjunto_al_Trabajador_de_estructura_propia_y_rechaza_al_Trabajador_fuera_de_cartera(bool hayDocumentoOperativo)
    {
        using var reloj = RelojDePrueba.FijarDia();
        var escenario = await SembrarEscenarioAsync();
        await using var contexto = escenario.Contexto;
        var conversacion = await contexto.Conversaciones.SingleAsync(c => c.Id == escenario.ConversacionId);
        var subcontrata = Empresa.CrearComoSubcontrata("Empresa subcontratista fuera de cartera", null, NivelServicioSubcontrata.Gestionada.ToString());
        var trabajadorFuera = Trabajador.DeSubcontrata(subcontrata.Id, "Iker", "Fuera", "33445566R");
        contexto.Empresas.Add(subcontrata);
        contexto.Trabajadores.Add(trabajadorFuera);

        var gestorCaeId = Guid.NewGuid();
        var ahora = DateTime.UtcNow;
        var operacion = AsignacionOperacion.Interna(_tenant, ServicioCae.Outbound,
            AmbitoAsignacion.DeRelacionCliente(conversacion.ClienteId!.Value), ahora, null, ahora);
        contexto.AsignacionesOperacion.Add(operacion);
        contexto.AsignacionesCartera.Add(AsignacionCartera.Interna(operacion, gestorCaeId, AmbitoAsignacion.Universal, ahora, null, ahora));

        if (hayDocumentoOperativo)
        {
            foreach (var trabajadorId in new[] { escenario.TrabajadorId, trabajadorFuera.Id })
                contexto.Documentos.Add(Documento.DeTrabajador(trabajadorId, escenario.TipoDocumentoId,
                    new DateOnly(2026, 7, 1), VigenciaDocumento.VenceEl(new DateOnly(2027, 7, 1))));
        }
        await contexto.SaveChangesAsync();

        var usuario = new CurrentUserServiceFalso(gestorCaeId, Roles.GestorCae, tenantOrigenId: _tenant);
        var alcance = new AlcanceDatosService(contexto, usuario, new TenantActualAmbiental { TenantId = _tenant }, new SesionPrivilegiadaAusente());
        var almacenamiento = AlmacenamientoConAdjuntoSembrado();
        var mediadorFuera = new MediatorDocumentoFalso(
            resultadoCrear: Result.Fallo<Guid>(Error.Crear("Documento.PropietarioNoEncontrado", "No encontramos este trabajador.")),
            resultadoRenovar: Result.Fallo<Guid>(Error.Crear("Documento.NoEncontrado", "No encontramos este documento.")));
        var comando = new ActualizarDocumentoDesdeAdjuntoCommand(escenario.AdjuntoId, escenario.TipoDocumentoId,
            trabajadorFuera.Id, null, new DateOnly(2026, 8, 1), null, null);

        var denegado = await Handler(contexto, mediadorFuera, almacenamiento, alcance, usuario).Handle(comando, CancellationToken.None);

        denegado.EsFallido.Should().BeTrue();
        denegado.Error.Codigo.Should().Be("Adjunto.DestinoNoValido");
        almacenamiento.Aperturas.Should().Be(0);
        mediadorFuera.ComandoCrearRecibido.Should().BeNull();
        mediadorFuera.ComandoRenovarRecibido.Should().BeNull();

        var mediadorDentro = new MediatorDocumentoFalso();
        var permitido = await Handler(contexto, mediadorDentro, almacenamiento, alcance, usuario)
            .Handle(comando with { TrabajadorId = escenario.TrabajadorId }, CancellationToken.None);

        permitido.EsExitoso.Should().BeTrue();
        almacenamiento.Aperturas.Should().Be(1);
        (mediadorDentro.ComandoCrearRecibido is not null).Should().Be(!hayDocumentoOperativo);
        (mediadorDentro.ComandoRenovarRecibido is not null).Should().Be(hayDocumentoOperativo);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_guarda_de_Empresa_consulta_el_alcance_de_gestion_y_no_el_de_lectura(bool hayDocumentoOperativo)
    {
        using var reloj = RelojDePrueba.FijarDia();
        var escenario = await SembrarEscenarioAsync();
        await using var contexto = escenario.Contexto;
        var conversacion = await contexto.Conversaciones.SingleAsync(c => c.Id == escenario.ConversacionId);
        var empresaContraparte = Empresa.CrearComoContraparte("Empresa contraparte de solo lectura", "B10380244");
        var tipoDocumento = new TipoDocumento("Seguro de responsabilidad civil", 12, true, 1, AmbitoAplicacion.Empresa);
        contexto.Empresas.Add(empresaContraparte);
        contexto.TiposDocumento.Add(tipoDocumento);

        if (hayDocumentoOperativo)
            contexto.Documentos.Add(Documento.DeEmpresa(empresaContraparte.Id, tipoDocumento.Id,
                new DateOnly(2026, 7, 1), VigenciaDocumento.VenceEl(new DateOnly(2027, 7, 1))));
        await contexto.SaveChangesAsync();

        (await contexto.Documentos.Operativos().AnyAsync(d =>
            d.EmpresaId == empresaContraparte.Id && d.TipoDocumentoId == tipoDocumento.Id)).Should().Be(hayDocumentoOperativo);

        // El doble separa lectura y gestión para fijar qué alcance consulta la guarda. En el servicio real
        // los dos solo difieren para el rol Cliente, que AutorizacionEscrituraBehavior ya corta antes de este handler.
        var alcance = new AlcanceDatosServiceFalso(clienteIds: [conversacion.ClienteId!.Value],
            empresaIds: [empresaContraparte.Id], empresaIdsParaGestion: []);
        (await alcance.EmpresaVisibleAsync(empresaContraparte.Id)).Should().BeTrue();
        (await alcance.EmpresaParaGestionVisibleAsync(empresaContraparte.Id)).Should().BeFalse();

        var usuario = new CurrentUserServiceFalso(Guid.NewGuid(), Roles.GestorCae, tenantOrigenId: _tenant);
        var almacenamiento = AlmacenamientoConAdjuntoSembrado();
        var mediador = new MediatorDocumentoFalso();
        var comando = new ActualizarDocumentoDesdeAdjuntoCommand(escenario.AdjuntoId, tipoDocumento.Id,
            null, empresaContraparte.Id, new DateOnly(2026, 8, 1), null, null);

        var resultado = await Handler(contexto, mediador, almacenamiento, alcance, usuario).Handle(comando, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Adjunto.DestinoNoValido");
        almacenamiento.Aperturas.Should().Be(0);
        mediador.ComandoCrearRecibido.Should().BeNull();
        mediador.ComandoRenovarRecibido.Should().BeNull();

        // Control positivo: con la Empresa en el alcance de gestión el mismo comando llega a Crear o Renovar.
        var alcanceGestion = new AlcanceDatosServiceFalso(clienteIds: [conversacion.ClienteId!.Value],
            empresaIds: [empresaContraparte.Id], empresaIdsParaGestion: [empresaContraparte.Id]);
        var mediadorPermitido = new MediatorDocumentoFalso();
        var permitido = await Handler(contexto, mediadorPermitido, almacenamiento, alcanceGestion, usuario).Handle(comando, CancellationToken.None);

        permitido.EsExitoso.Should().BeTrue();
        almacenamiento.Aperturas.Should().Be(1);
        (mediadorPermitido.ComandoCrearRecibido is not null).Should().Be(!hayDocumentoOperativo);
        (mediadorPermitido.ComandoRenovarRecibido is not null).Should().Be(hayDocumentoOperativo);
    }

    [Fact]
    public async Task Si_el_comando_interno_falla_propaga_el_error_y_no_publica_nada()
    {
        var (contexto, adjuntoId, _, trabajadorId, tipoDocumentoId) = await SembrarEscenarioAsync();

        var fallo = Result.Fallo<Guid>(Error.Crear("Documento.AmbitoIncorrecto", "No cuadra el ámbito."));
        var mediatorFalso = new MediatorDocumentoFalso(resultadoCrear: fallo);
        var almacenamiento = AlmacenamientoConAdjuntoSembrado();
        var handler = Handler(contexto, mediatorFalso, almacenamiento);

        var comando = new ActualizarDocumentoDesdeAdjuntoCommand(
            adjuntoId, tipoDocumentoId, trabajadorId, null, new DateOnly(2026, 8, 1), null, null);

        var resultado = await handler.Handle(comando, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Documento.AmbitoIncorrecto");
        mediatorFalso.Publicados.Should().BeEmpty();
        // La copia ya se había guardado antes de delegar: si Crear la
        // rechaza (p. ej. ámbito documental incorrecto), no puede quedar
        // huérfana. Solo sobrevive el adjunto original de la conversación.
        mediatorFalso.ComandoCrearRecibido.Should().NotBeNull();
        almacenamiento.Identificadores.Should().BeEquivalentTo(["adjuntos/certificado.pdf"]);
        contexto.ChangeTracker.HasChanges().Should().BeFalse("la transición del adjunto no puede quedar para otro guardado");
    }

    [Fact]
    public async Task Si_la_renovacion_interna_falla_borra_la_copia_y_conserva_el_adjunto_original()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var (contexto, adjuntoId, _, trabajadorId, tipoDocumentoId) = await SembrarEscenarioAsync();

        var documentoExistente = Documento.DeTrabajador(trabajadorId, tipoDocumentoId, new DateOnly(2026, 7, 1), VigenciaDocumento.VenceEl(new DateOnly(2027, 7, 1)));
        contexto.Documentos.Add(documentoExistente);
        await contexto.SaveChangesAsync();

        var mediatorFalso = new MediatorDocumentoFalso(
            resultadoRenovar: Result.Fallo<Guid>(Error.Crear("Documento.NoEncontrado", "No encontramos este documento.")));
        var almacenamiento = AlmacenamientoConAdjuntoSembrado();
        var handler = Handler(contexto, mediatorFalso, almacenamiento);

        var comando = new ActualizarDocumentoDesdeAdjuntoCommand(
            adjuntoId, tipoDocumentoId, trabajadorId, null, new DateOnly(2026, 8, 1), null, null);

        var resultado = await handler.Handle(comando, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Documento.NoEncontrado");
        mediatorFalso.ComandoRenovarRecibido.Should().NotBeNull();
        mediatorFalso.Publicados.Should().BeEmpty();
        almacenamiento.Identificadores.Should().BeEquivalentTo(["adjuntos/certificado.pdf"]);
        contexto.ChangeTracker.HasChanges().Should().BeFalse();
    }

    /// <summary>Auditoría módulo 6: un adjunto de un buzón personal ajeno no debe poder convertirse en Documento por otro gestor.</summary>
    [Fact]
    public async Task Un_adjunto_de_un_buzon_personal_ajeno_no_se_puede_usar()
    {
        var contexto = CrearContexto();

        var empresa = new Empresa("Empresa Buzón Ajeno S.L.", "B10380186");
        contexto.Empresas.Add(empresa);
        await contexto.SaveChangesAsync();

        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Marta", "Ruiz", "11223344B");
        var tipoDocumento = new TipoDocumento("Certificado de formación", 12, true, 1, AmbitoAplicacion.Trabajador);
        contexto.Trabajadores.Add(trabajador);
        contexto.TiposDocumento.Add(tipoDocumento);
        await contexto.SaveChangesAsync();

        var conversacion = new Conversacion("Documentación recibida en buzón personal");
        var conexionAjenaId = Guid.NewGuid();
        conversacion.AsociarConexion(conexionAjenaId, "hilo-externo-ajeno");
        contexto.Conversaciones.Add(conversacion);
        await contexto.SaveChangesAsync();

        var mensaje = conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "cliente@ejemplo.com", "Adjunto el certificado");
        await contexto.SaveChangesAsync();

        var adjunto = new AdjuntoMensaje(mensaje.Id, "certificado.pdf", "application/pdf", 1024, "adjuntos/certificado.pdf");
        contexto.AdjuntosMensaje.Add(adjunto);
        await contexto.SaveChangesAsync();

        var mediatorFalso = new MediatorDocumentoFalso();
        var handler = Handler(contexto, mediatorFalso, new AlmacenamientoEnMemoriaFalso(), new AlcanceDatosServiceFalso(conexionesIntegracionAjenas: [conexionAjenaId]));

        var comando = new ActualizarDocumentoDesdeAdjuntoCommand(
            adjunto.Id, tipoDocumento.Id, trabajador.Id, null, new DateOnly(2026, 8, 1), null, null);

        var resultado = await handler.Handle(comando, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Adjunto.NoEncontrado");
        mediatorFalso.ComandoCrearRecibido.Should().BeNull();
        mediatorFalso.ComandoRenovarRecibido.Should().BeNull();
    }

    [Fact]
    public async Task Sin_propietario_falla_la_validacion()
    {
        var validador = new ActualizarDocumentoDesdeAdjuntoCommandValidator();
        var comando = new ActualizarDocumentoDesdeAdjuntoCommand(
            Guid.NewGuid(), Guid.NewGuid(), null, null, new DateOnly(2026, 8, 1), null, null);

        var resultado = await validador.ValidateAsync(comando);

        resultado.IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task Una_fecha_de_emision_de_un_mes_futuro_falla_la_validacion()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var validador = new ActualizarDocumentoDesdeAdjuntoCommandValidator();
        var mesQueViene = DiaDeNegocio.Hoy().AddMonths(1);
        var comando = new ActualizarDocumentoDesdeAdjuntoCommand(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, new DateOnly(mesQueViene.Year, mesQueViene.Month, 1), null, null);

        var resultado = await validador.ValidateAsync(comando);

        resultado.IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task El_mes_actual_pasa_la_validacion()
    {
        using var reloj = RelojDePrueba.FijarDia();
        var validador = new ActualizarDocumentoDesdeAdjuntoCommandValidator();
        var comando = new ActualizarDocumentoDesdeAdjuntoCommand(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, DiaDeNegocio.Hoy(), null, null);

        var resultado = await validador.ValidateAsync(comando);

        resultado.IsValid.Should().BeTrue();
    }

    private ActualizarDocumentoDesdeAdjuntoCommandHandler Handler(
        CaeManagerDbContext contexto, MediatorDocumentoFalso mediador, IFileStorageService almacenamiento,
        IAlcanceDatosService? alcance = null, ICurrentUserService? usuario = null) =>
        new(contexto, new AdjuntoMensajeRepository(contexto), alcance ?? new AlcanceDatosServiceFalso(), contexto, mediador, mediador, almacenamiento,
            usuario ?? new CurrentUserServiceFalso(Guid.NewGuid()), new TenantActualAmbiental { TenantId = _tenant },
            NullLogger<ActualizarDocumentoDesdeAdjuntoCommandHandler>.Instance);

    private async Task<(CaeManagerDbContext Contexto, Guid AdjuntoId, Guid ConversacionId, Guid TrabajadorId, Guid TipoDocumentoId)> SembrarEscenarioAsync()
    {
        var contexto = CrearContexto();

        var cliente = Empresa.CrearComoCliente("Cliente Actualizar Documento S.L.", "B10380194", false, null, null);
        var empresa = new Empresa("Empresa Actualizar Documento S.L.", "B10380186");
        contexto.Empresas.Add(cliente);
        contexto.Empresas.Add(empresa);
        await contexto.SaveChangesAsync();

        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Marta", "Ruiz", "11223344B");
        var tipoDocumento = new TipoDocumento("Certificado de formación", 12, true, 1, AmbitoAplicacion.Trabajador);
        contexto.Trabajadores.Add(trabajador);
        contexto.TiposDocumento.Add(tipoDocumento);
        await contexto.SaveChangesAsync();

        var conversacion = new Conversacion("Documentación recibida");
        conversacion.AsignarCliente(cliente.Id);
        contexto.Conversaciones.Add(conversacion);
        await contexto.SaveChangesAsync();

        var mensaje = conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "cliente@ejemplo.com", "Adjunto el certificado");
        await contexto.SaveChangesAsync();

        var adjunto = new AdjuntoMensaje(mensaje.Id, "certificado.pdf", "application/pdf", 1024, "adjuntos/certificado.pdf");
        contexto.AdjuntosMensaje.Add(adjunto);
        await contexto.SaveChangesAsync();

        return (contexto, adjunto.Id, conversacion.Id, trabajador.Id, tipoDocumento.Id);
    }

    private CaeManagerDbContext CrearContexto()
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }

    private static readonly byte[] ContenidoAdjuntoDePrueba = Encoding.UTF8.GetBytes("%PDF-contenido del certificado de prueba");

    /// <summary>El adjunto de <see cref="SembrarEscenarioAsync"/> siempre vive en "adjuntos/certificado.pdf" — se preseeda con ese contenido para poder leer la copia que el handler debe producir.</summary>
    private static AlmacenamientoEnMemoriaFalso AlmacenamientoConAdjuntoSembrado()
    {
        var almacenamiento = new AlmacenamientoEnMemoriaFalso();
        almacenamiento.Sembrar("adjuntos/certificado.pdf", ContenidoAdjuntoDePrueba);
        return almacenamiento;
    }

    /// <summary>Fake en memoria de <see cref="IFileStorageService"/> — a diferencia de otros fakes del repo (que lanzan por no necesitarlo), este SÍ Guarda/Abre de verdad: hace falta para probar la copia a una clave propia del Documento (auditoría módulo 6).</summary>
    internal sealed class AlmacenamientoEnMemoriaFalso : IFileStorageService
    {
        private readonly Dictionary<string, byte[]> _archivos = [];

        public void Sembrar(string identificador, byte[] contenido) => _archivos[identificador] = contenido;

        public byte[] Leer(string identificador) => _archivos[identificador];

        public IReadOnlyCollection<string> Identificadores => _archivos.Keys;

        public int Aperturas { get; private set; }

        public async Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default)
        {
            using var memoria = new MemoryStream();
            await contenido.CopyToAsync(memoria, cancellationToken);
            var identificador = $"documentos/{Guid.NewGuid():N}{Path.GetExtension(nombreArchivoOriginal)}";
            _archivos[identificador] = memoria.ToArray();
            return identificador;
        }

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default)
        {
            Aperturas++;
            return Task.FromResult<Stream>(new MemoryStream(_archivos[identificador]));
        }

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default)
        {
            _archivos.Remove(identificador);
            return Task.CompletedTask;
        }
    }

    /// <summary>Resuelve únicamente Crear/RenovarDocumentoCommand con el Result preconfigurado — mismo patrón que MediatorDeUnSoloComandoFalso de PedirPrioridadValidacionCommandTests, extendido para capturar también lo publicado.</summary>
    private class MediatorDocumentoFalso(Result<Guid>? resultadoCrear = null, Result<Guid>? resultadoRenovar = null) : IMediator
    {
        public CrearDocumentoCommand? ComandoCrearRecibido { get; private set; }
        public RenovarDocumentoCommand? ComandoRenovarRecibido { get; private set; }
        public List<INotification> Publicados { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            switch (request)
            {
                case CrearDocumentoCommand crear:
                    ComandoCrearRecibido = crear;
                    return Task.FromResult((TResponse)(object)(resultadoCrear ?? Result.Exito(crear.DocumentoIdReservado!.Value)));
                case RenovarDocumentoCommand renovar:
                    ComandoRenovarRecibido = renovar;
                    return Task.FromResult((TResponse)(object)(resultadoRenovar ?? Result.Exito(renovar.DocumentoIdReservado!.Value)));
                default:
                    throw new NotSupportedException("Este fake solo resuelve Crear/RenovarDocumentoCommand.");
            }
        }

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default)
        {
            Publicados.Add((INotification)notification);
            return Task.CompletedTask;
        }

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification
        {
            Publicados.Add(notification);
            return Task.CompletedTask;
        }
    }
}
