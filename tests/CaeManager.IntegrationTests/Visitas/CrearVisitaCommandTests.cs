using CaeManager.Domain.Common;
using CaeManager.Application.Visitas.Antelacion;
using CaeManager.Application.Visitas.Commands.CrearVisita;
using CaeManager.Application.Visitas.Eventos;
using CaeManager.Application.Visitas.PaqueteDocumental;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.Domain.Visitas;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Visitas;

/// <summary>
/// Project-Hydra-Negocio/tecnico/docs/COMUNICACIONES.md § 16.7: "Eventos del sistema en el timeline —
/// Visitas + Documentos en v1". Cubre que crear una Visita desde una
/// SugerenciaVisitaCorreo publica VisitaCreadaEvent con la Conversacion de
/// origen — el resto de CrearVisitaCommandHandler (validaciones, paquete
/// documental) no tenía cobertura previa y queda fuera de este PR.
/// </summary>
public class CrearVisitaCommandTests : IAsyncLifetime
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
    public async Task Publica_el_evento_de_visita_creada_cuando_viene_de_una_sugerencia()
    {
        await using var contexto = CrearContexto();

        var cliente = Empresa.CrearComoCliente("Cliente Visita Guiada S.L.", "B10380194", false, null, null);
        var empresa = new Empresa("Empresa Visita Guiada S.L.", "B10380186");
        contexto.Empresas.Add(cliente);
        contexto.Empresas.Add(empresa);
        await contexto.SaveChangesAsync();

        var centro = new Centro(cliente.Id, empresa.Id, "Centro Visita Guiada");
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Ana", "García", "12345678Z");
        contexto.Centros.Add(centro);
        contexto.Trabajadores.Add(trabajador);
        await contexto.SaveChangesAsync();

        var conversacion = new Conversacion("Solicitud de visita", cliente.Id);
        contexto.Conversaciones.Add(conversacion);
        await contexto.SaveChangesAsync();

        var mensaje = conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "cliente@ejemplo.com", "Necesitamos una visita mañana");
        await contexto.SaveChangesAsync();

        var sugerencia = new SugerenciaVisitaCorreo(mensaje.Id, centro.Id, DiaDeNegocio.Hoy().AddDays(1), null, "Pide visita mañana", 90, 90, 90);
        contexto.SugerenciasVisitaCorreo.Add(sugerencia);
        await contexto.SaveChangesAsync();

        var publicador = new PublicadorDeMentira();
        var handler = new CrearVisitaCommandHandler(
            new VisitaRepository(contexto), new VisitaTrabajadorRepository(contexto),
            contexto, contexto, contexto,
            new SugerenciaVisitaCorreoRepository(contexto), contexto,
            new PaqueteDocumentalDeMentira(), new EvaluadorExpedienteDeMentira(), new CurrentUserServiceFalso(), publicador, contexto,
            NullLogger<CrearVisitaCommandHandler>.Instance, new AlcanceDatosServiceFalso(),
            new ConversacionRepository(contexto), contexto);

        var comando = new CrearVisitaCommand(
            centro.Id, DiaDeNegocio.Hoy().AddDays(1), DiaDeNegocio.Hoy().AddDays(1),
            [trabajador.Id], Notas: null, SugerenciaVisitaCorreoId: sugerencia.Id);

        var resultado = await handler.Handle(comando, CancellationToken.None);

        resultado.EsFallido.Should().BeFalse();
        publicador.Publicados.Should().ContainSingle()
            .Which.Should().BeOfType<VisitaCreadaEvent>()
            .Which.Should().BeEquivalentTo(new VisitaCreadaEvent(conversacion.Id, resultado.Valor, conversacion.Version));
        await using var lectura = CrearContexto();
        (await lectura.Visitas.SingleAsync(v => v.Id == resultado.Valor)).Origen.Should().Be(OrigenVisita.Correo,
            "una Visita creada desde una sugerencia de correo conserva su origen");
    }

    [Fact]
    public async Task Una_sugerencia_detectada_por_WhatsApp_crea_una_visita_de_origen_WhatsApp()
    {
        await using var contexto = CrearContexto();

        var cliente = Empresa.CrearComoCliente("Cliente Visita WhatsApp S.L.", "B10380194", false, null, null);
        var empresa = new Empresa("Empresa Visita Guiada S.L.", "B10380186");
        contexto.Empresas.Add(cliente);
        contexto.Empresas.Add(empresa);
        await contexto.SaveChangesAsync();

        var centro = new Centro(cliente.Id, empresa.Id, "Centro Visita Guiada");
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Ana", "García", "12345678Z");
        contexto.Centros.Add(centro);
        contexto.Trabajadores.Add(trabajador);
        await contexto.SaveChangesAsync();

        var conversacion = new Conversacion("Solicitud de visita", cliente.Id);
        contexto.Conversaciones.Add(conversacion);
        await contexto.SaveChangesAsync();

        var mensaje = conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.WhatsApp, "+34600000000", "Necesitamos una visita mañana");
        await contexto.SaveChangesAsync();

        var sugerencia = new SugerenciaVisitaCorreo(mensaje.Id, centro.Id, DiaDeNegocio.Hoy().AddDays(1), null, "Pide visita mañana", 90, 90, 90);
        contexto.SugerenciasVisitaCorreo.Add(sugerencia);
        await contexto.SaveChangesAsync();

        var publicador = new PublicadorDeMentira();
        var handler = new CrearVisitaCommandHandler(
            new VisitaRepository(contexto), new VisitaTrabajadorRepository(contexto),
            contexto, contexto, contexto,
            new SugerenciaVisitaCorreoRepository(contexto), contexto,
            new PaqueteDocumentalDeMentira(), new EvaluadorExpedienteDeMentira(), new CurrentUserServiceFalso(), publicador, contexto,
            NullLogger<CrearVisitaCommandHandler>.Instance, new AlcanceDatosServiceFalso(),
            new ConversacionRepository(contexto), contexto);

        var comando = new CrearVisitaCommand(
            centro.Id, DiaDeNegocio.Hoy().AddDays(1), DiaDeNegocio.Hoy().AddDays(1),
            [trabajador.Id], Notas: null, SugerenciaVisitaCorreoId: sugerencia.Id);

        var resultado = await handler.Handle(comando, CancellationToken.None);

        resultado.EsFallido.Should().BeFalse();
        publicador.Publicados.Should().ContainSingle()
            .Which.Should().BeOfType<VisitaCreadaEvent>()
            .Which.Should().BeEquivalentTo(new VisitaCreadaEvent(conversacion.Id, resultado.Valor, conversacion.Version));
        await using var lectura = CrearContexto();
        (await lectura.Visitas.SingleAsync(v => v.Id == resultado.Valor)).Origen.Should().Be(OrigenVisita.WhatsApp,
            "el origen sale del canal del mensaje de la sugerencia, no de que exista una");
    }

    [Fact]
    public async Task Una_sugerencia_cuyo_mensaje_no_se_encuentra_no_se_aplica_y_crea_una_visita_de_origen_Manual()
    {
        // MensajeId no tiene clave foránea: el mensaje puede haberse retirado. Sin mensaje no hay Conversación con la
        // que comprobar la Asignación de Cartera, y la sugerencia huérfana falla cerrado igual que al descartarla
        // (DescartarSugerenciaVisitaCorreoCommandHandler, #1424): se trata como un Id que no existe, así que la Visita
        // nace como Manual y no como «desde correo».
        var origen = await CrearVisitaDesdeSugerenciaAsync(
            (contexto, _) => Task.FromResult(Guid.NewGuid()));

        origen.Should().Be(OrigenVisita.Manual);
    }

    [Fact]
    public async Task Una_conversacion_de_WhatsApp_con_un_mensaje_de_correo_crea_una_visita_de_origen_Correo()
    {
        // Hilo mixto (Conversacion.AbsorberMensajesDe): la conversación es de WhatsApp, pero la sugerencia
        // nació de un mensaje de correo. Manda el canal del MENSAJE, no el de la conversación.
        var origen = await CrearVisitaDesdeSugerenciaAsync(async (contexto, centro) =>
        {
            var conversacion = Conversacion.CrearWhatsApp("+34600000001", Guid.NewGuid(), clienteId: centro.ClienteId, ejecutivoId: null);
            contexto.Conversaciones.Add(conversacion);
            await contexto.SaveChangesAsync();
            conversacion.Canal.Should().Be(CanalConversacion.WhatsApp, "control: el hilo es de WhatsApp");

            var mensaje = conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "cliente@ejemplo.com", "Necesitamos una visita mañana");
            await contexto.SaveChangesAsync();
            return mensaje.Id;
        });

        origen.Should().Be(OrigenVisita.Correo);
    }

    /// <summary>Alta de Visita desde una sugerencia cuyo mensaje fabrica <paramref name="crearMensaje"/>; devuelve el origen guardado.</summary>
    private async Task<OrigenVisita> CrearVisitaDesdeSugerenciaAsync(
        Func<CaeManagerDbContext, Centro, Task<Guid>> crearMensaje)
    {
        await using var contexto = CrearContexto();

        var cliente = Empresa.CrearComoCliente("Cliente Origen Visita S.L.", "B10380194", false, null, null);
        var empresa = new Empresa("Empresa Origen Visita S.L.", "B10380186");
        contexto.Empresas.Add(cliente);
        contexto.Empresas.Add(empresa);
        await contexto.SaveChangesAsync();

        var centro = new Centro(cliente.Id, empresa.Id, "Centro Origen Visita");
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Ana", "García", "12345678Z");
        contexto.Centros.Add(centro);
        contexto.Trabajadores.Add(trabajador);
        await contexto.SaveChangesAsync();

        var mensajeId = await crearMensaje(contexto, centro);
        var sugerencia = new SugerenciaVisitaCorreo(mensajeId, centro.Id, DiaDeNegocio.Hoy().AddDays(1), null, "Pide visita mañana", 90, 90, 90);
        contexto.SugerenciasVisitaCorreo.Add(sugerencia);
        await contexto.SaveChangesAsync();

        var handler = new CrearVisitaCommandHandler(
            new VisitaRepository(contexto), new VisitaTrabajadorRepository(contexto),
            contexto, contexto, contexto,
            new SugerenciaVisitaCorreoRepository(contexto), contexto,
            new PaqueteDocumentalDeMentira(), new EvaluadorExpedienteDeMentira(), new CurrentUserServiceFalso(), new PublicadorDeMentira(), contexto,
            NullLogger<CrearVisitaCommandHandler>.Instance, new AlcanceDatosServiceFalso(),
            new ConversacionRepository(contexto), contexto);

        var resultado = await handler.Handle(new CrearVisitaCommand(
            centro.Id, DiaDeNegocio.Hoy().AddDays(1), DiaDeNegocio.Hoy().AddDays(1),
            [trabajador.Id], Notas: null, SugerenciaVisitaCorreoId: sugerencia.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeFalse();
        await using var lectura = CrearContexto();
        return (await lectura.Visitas.SingleAsync(v => v.Id == resultado.Valor)).Origen;
    }

    [Fact]
    public async Task No_publica_nada_cuando_la_visita_se_crea_sin_sugerencia()
    {
        await using var contexto = CrearContexto();

        var cliente = Empresa.CrearComoCliente("Cliente Visita Directa S.L.", "B10380194", false, null, null);
        var empresa = new Empresa("Empresa Visita Directa S.L.", "B10380186");
        contexto.Empresas.Add(cliente);
        contexto.Empresas.Add(empresa);
        await contexto.SaveChangesAsync();

        var centro = new Centro(cliente.Id, empresa.Id, "Centro Visita Directa");
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Luis", "Pérez", "87654321X");
        contexto.Centros.Add(centro);
        contexto.Trabajadores.Add(trabajador);
        await contexto.SaveChangesAsync();

        var publicador = new PublicadorDeMentira();
        var handler = new CrearVisitaCommandHandler(
            new VisitaRepository(contexto), new VisitaTrabajadorRepository(contexto),
            contexto, contexto, contexto,
            new SugerenciaVisitaCorreoRepository(contexto), contexto,
            new PaqueteDocumentalDeMentira(), new EvaluadorExpedienteDeMentira(), new CurrentUserServiceFalso(), publicador, contexto,
            NullLogger<CrearVisitaCommandHandler>.Instance, new AlcanceDatosServiceFalso(),
            new ConversacionRepository(contexto), contexto);

        var comando = new CrearVisitaCommand(
            centro.Id, DiaDeNegocio.Hoy().AddDays(1), DiaDeNegocio.Hoy().AddDays(1),
            [trabajador.Id], Notas: null);

        var resultado = await handler.Handle(comando, CancellationToken.None);

        resultado.EsFallido.Should().BeFalse();
        publicador.Publicados.Should().BeEmpty();
        await using var lectura = CrearContexto();
        (await lectura.Visitas.SingleAsync(v => v.Id == resultado.Valor)).Origen.Should().Be(OrigenVisita.Manual,
            "D-21: la Visita dada de alta a mano guarda Manual, no Plataforma");
    }

    /// <summary>
    /// Contacto de la Visita (decisión de producto, 2026-10-16): al crearla se rellena por defecto con el contacto del
    /// Centro, en una columna propia de la Visita. Cambiar después el contacto del Centro no cambia el de la Visita.
    /// </summary>
    [Fact]
    public async Task Al_crear_la_visita_copia_el_contacto_del_Centro_en_su_propio_contacto()
    {
        await using var contexto = CrearContexto();

        var cliente = Empresa.CrearComoCliente("Cliente Contacto Visita S.L.", "B10380194", false, null, null);
        var empresa = new Empresa("Empresa Contacto Visita S.L.", "B10380186");
        contexto.Empresas.AddRange(cliente, empresa);
        await contexto.SaveChangesAsync();

        var centro = new Centro(cliente.Id, empresa.Id, "Centro Contacto Visita", contacto: "Pedro Salas 954 555 010");
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Luis", "Pérez", "87654321X");
        contexto.Centros.Add(centro);
        contexto.Trabajadores.Add(trabajador);
        await contexto.SaveChangesAsync();

        var handler = new CrearVisitaCommandHandler(
            new VisitaRepository(contexto), new VisitaTrabajadorRepository(contexto),
            contexto, contexto, contexto,
            new SugerenciaVisitaCorreoRepository(contexto), contexto,
            new PaqueteDocumentalDeMentira(), new EvaluadorExpedienteDeMentira(), new CurrentUserServiceFalso(), new PublicadorDeMentira(), contexto,
            NullLogger<CrearVisitaCommandHandler>.Instance, new AlcanceDatosServiceFalso(),
            new ConversacionRepository(contexto), contexto);

        var resultado = await handler.Handle(new CrearVisitaCommand(
            centro.Id, DiaDeNegocio.Hoy().AddDays(1), DiaDeNegocio.Hoy().AddDays(1), [trabajador.Id], Notas: null), CancellationToken.None);
        resultado.EsExitoso.Should().BeTrue();

        centro.Actualizar(centro.Nombre, null, null, "Otra persona del Centro", null);
        await contexto.SaveChangesAsync();

        await using var lectura = CrearContexto();
        var visita = await lectura.Visitas.SingleAsync(v => v.Id == resultado.Valor);
        visita.ContactoNombre.Should().Be("Pedro Salas 954 555 010",
            "el contacto se copia al crear y es de la Visita: cambiar el del Centro después no lo arrastra");
        visita.ContactoTelefono.Should().BeNull("el contacto del Centro es texto libre y no se parte en teléfono");
        visita.ContactoCorreo.Should().BeNull();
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

    private class PaqueteDocumentalDeMentira : IPaqueteDocumentalVisitaService
    {
        public Task GenerarYEnviarAsync(Guid visitaId, DestinoPaqueteVisita destino, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<string?> MotivoParaNoUsarDestinoAsync(DestinoPaqueteVisita destino, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task<PaqueteDocumentalZip?> ConstruirAsync(Guid visitaId, bool conIndiceDeNoIncluidos = false,
            Func<CaeManager.Application.Documentos.PaqueteDocumental.RevisionFirmas, Task<bool>>? confirmarFirmasAsync = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<PaqueteDocumentalZip?>(null);

        public Task<LoQueNoViaja> LoQueNoViajaraAsync(Guid visitaId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LoQueNoViaja([], [], [], []));
    }

    private class EvaluadorExpedienteDeMentira : IEvaluadorExpedienteVisitaService
    {
        public Task<bool> EvaluarAsync(Guid visitaId, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task EvaluarPorDocumentoAsync(Guid documentoId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private class PublicadorDeMentira : IPublisher
    {
        public List<INotification> Publicados { get; } = [];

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
