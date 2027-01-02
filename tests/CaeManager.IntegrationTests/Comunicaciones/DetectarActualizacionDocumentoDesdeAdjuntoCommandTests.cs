using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.DetectarActualizacionDocumentoDesdeAdjunto;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Cumplimiento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Comunicaciones;

/// <summary>
/// Project-Hydra-Negocio/tecnico/docs/COMUNICACIONES.md § 12.7 — decisión del usuario, 2026-08-08: la
/// llamada a IA externa sobre adjuntos de conversación queda apagada por
/// defecto (<see cref="ExtraccionDocumentoAdjuntoOptions"/>). Las pruebas fijan las
/// condiciones de acceso y del interruptor y, con la extracción activa, el rechazo
/// local previo y la reserva de memoria durante el análisis.
/// </summary>
public class DetectarActualizacionDocumentoDesdeAdjuntoCommandTests : IAsyncLifetime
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
    public async Task Con_el_kill_switch_apagado_no_detecta_nada_y_no_llama_al_router()
    {
        await using var contexto = CrearContexto();

        var cliente = Empresa.CrearComoCliente("Cliente Deteccion Documento S.L.", "B10380194", false, null, null);
        contexto.Empresas.Add(cliente);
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

        var opciones = Options.Create(new ExtraccionDocumentoAdjuntoOptions { Activa = false });
        var handler = new DetectarActualizacionDocumentoDesdeAdjuntoCommandHandler(
            contexto, new AlcanceDatosServiceFalso(), new AlmacenamientoQueNuncaSeDebeLlamar(),
            new RouterQueNuncaSeDebeLlamar(), opciones, contexto, contexto, contexto,
            new InstruccionTratamientoIaSiempreHabilitada(), new TenantActualFalso(_tenant), new CurrentUserServiceFalso(rol: "GestorCae"), PresupuestoDePrueba());

        var resultado = await handler.Handle(new DetectarActualizacionDocumentoDesdeAdjuntoCommand(adjunto.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.TipoDocumentoId.Should().BeNull();
        resultado.Valor.TrabajadorId.Should().BeNull();
        resultado.Valor.EmpresaId.Should().BeNull();
        resultado.Valor.FechaEmision.Should().BeNull();
        resultado.Valor.ConfianzaGeneral.Should().Be(0);
    }

    /// <summary>
    /// Una imagen en línea (IsInline) sale de la lista y del reparto, pero se sigue pudiendo analizar a demanda: un DNI pegado
    /// en el cuerpo del correo se lee desde el adjunto del mensaje. La consulta por Id no filtra IsInline.
    /// </summary>
    [Fact]
    public async Task Una_imagen_en_linea_se_sigue_pudiendo_analizar_por_su_Id()
    {
        await using var contexto = CrearContexto();

        var conversacion = new Conversacion("Sin clasificar");
        contexto.Conversaciones.Add(conversacion);
        await contexto.SaveChangesAsync();

        var mensaje = conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "remitente@ejemplo.com", "DNI pegado en el cuerpo");
        await contexto.SaveChangesAsync();

        var adjunto = new AdjuntoMensaje(mensaje.Id, "image001.png", "image/png", 2048, "adjuntos/image001.png", isInline: true);
        contexto.AdjuntosMensaje.Add(adjunto);
        await contexto.SaveChangesAsync();

        var opciones = Options.Create(new ExtraccionDocumentoAdjuntoOptions { Activa = false });
        var handler = new DetectarActualizacionDocumentoDesdeAdjuntoCommandHandler(
            contexto, new AlcanceDatosServiceFalso(), new AlmacenamientoQueNuncaSeDebeLlamar(),
            new RouterQueNuncaSeDebeLlamar(), opciones, contexto, contexto, contexto,
            new InstruccionTratamientoIaSiempreHabilitada(), new TenantActualFalso(_tenant), new CurrentUserServiceFalso(rol: "GestorCae"), PresupuestoDePrueba());

        var resultado = await handler.Handle(new DetectarActualizacionDocumentoDesdeAdjuntoCommand(adjunto.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("una imagen en línea no deja de ser un adjunto del mensaje");
    }

    [Fact]
    public async Task Un_adjunto_de_otro_tenant_no_es_visible()
    {
        await using var contexto = CrearContexto();
        var opciones = Options.Create(new ExtraccionDocumentoAdjuntoOptions { Activa = false });
        var handler = new DetectarActualizacionDocumentoDesdeAdjuntoCommandHandler(
            contexto, new AlcanceDatosServiceFalso(), new AlmacenamientoQueNuncaSeDebeLlamar(),
            new RouterQueNuncaSeDebeLlamar(), opciones, contexto, contexto, contexto,
            new InstruccionTratamientoIaSiempreHabilitada(), new TenantActualFalso(_tenant), new CurrentUserServiceFalso(rol: "GestorCae"), PresupuestoDePrueba());

        var resultado = await handler.Handle(new DetectarActualizacionDocumentoDesdeAdjuntoCommand(Guid.NewGuid()), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Adjunto.NoEncontrado");
    }

    /// <summary>Auditoría módulo 6: un hilo atado a un buzón personal ajeno no debe ser visible aunque comparta Cliente o no tenga Cliente asignado.</summary>
    [Fact]
    public async Task Un_adjunto_de_un_buzon_personal_ajeno_no_es_visible()
    {
        await using var contexto = CrearContexto();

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

        var opciones = Options.Create(new ExtraccionDocumentoAdjuntoOptions { Activa = false });
        var handler = new DetectarActualizacionDocumentoDesdeAdjuntoCommandHandler(
            contexto, new AlcanceDatosServiceFalso(conexionesIntegracionAjenas: [conexionAjenaId]), new AlmacenamientoQueNuncaSeDebeLlamar(),
            new RouterQueNuncaSeDebeLlamar(), opciones, contexto, contexto, contexto,
            new InstruccionTratamientoIaSiempreHabilitada(), new TenantActualFalso(_tenant), new CurrentUserServiceFalso(rol: "GestorCae"), PresupuestoDePrueba());

        var resultado = await handler.Handle(new DetectarActualizacionDocumentoDesdeAdjuntoCommand(adjunto.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Adjunto.NoEncontrado");
    }

    /// <summary>SEG-9: leer el adjunto de triage para detectar qué contiene es leerlo; misma puerta que la descarga.</summary>
    [Theory]
    [InlineData("Cliente", false)]
    [InlineData(null, false)]
    [InlineData("GestorCae", true)]
    public async Task Un_adjunto_de_triage_solo_se_analiza_con_un_rol_de_gestion(string? rol, bool permitido)
    {
        await using var contexto = CrearContexto();

        var conversacion = new Conversacion("Sin clasificar");
        contexto.Conversaciones.Add(conversacion);
        await contexto.SaveChangesAsync();

        var mensaje = conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "remitente@ejemplo.com", "Adjunto el certificado");
        await contexto.SaveChangesAsync();

        var adjunto = new AdjuntoMensaje(mensaje.Id, "certificado.pdf", "application/pdf", 1024, "adjuntos/certificado.pdf");
        contexto.AdjuntosMensaje.Add(adjunto);
        await contexto.SaveChangesAsync();

        var opciones = Options.Create(new ExtraccionDocumentoAdjuntoOptions { Activa = false });
        var handler = new DetectarActualizacionDocumentoDesdeAdjuntoCommandHandler(
            contexto, new AlcanceDatosServiceFalso(), new AlmacenamientoQueNuncaSeDebeLlamar(),
            new RouterQueNuncaSeDebeLlamar(), opciones, contexto, contexto, contexto,
            new InstruccionTratamientoIaSiempreHabilitada(), new TenantActualFalso(_tenant), new CurrentUserServiceFalso(rol: rol), PresupuestoDePrueba());

        var resultado = await handler.Handle(new DetectarActualizacionDocumentoDesdeAdjuntoCommand(adjunto.Id), CancellationToken.None);

        resultado.EsExitoso.Should().Be(permitido);
        if (!permitido) resultado.Error.Codigo.Should().Be("Adjunto.NoEncontrado");
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("Cliente", false)]
    [InlineData("GestorCae", true)]
    public async Task La_deteccion_en_un_hilo_con_ancla_visible_exige_un_rol_de_Comunicaciones(string? rol, bool permitido)
    {
        await using var contexto = CrearContexto();

        var clienteEmpresarial = Empresa.CrearComoCliente("Empresa de prueba S.L.", "B10380194", false, null, null);
        contexto.Empresas.Add(clienteEmpresarial);
        await contexto.SaveChangesAsync();

        var conversacion = new Conversacion("Documentación recibida");
        conversacion.AsignarCliente(clienteEmpresarial.Id);
        contexto.Conversaciones.Add(conversacion);
        await contexto.SaveChangesAsync();

        var mensaje = conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "cliente@ejemplo.com", "Adjunto el certificado");
        await contexto.SaveChangesAsync();

        var adjunto = new AdjuntoMensaje(mensaje.Id, "certificado.pdf", "application/pdf", 1024, "adjuntos/certificado.pdf");
        contexto.AdjuntosMensaje.Add(adjunto);
        await contexto.SaveChangesAsync();

        var opciones = Options.Create(new ExtraccionDocumentoAdjuntoOptions { Activa = false });
        var handler = new DetectarActualizacionDocumentoDesdeAdjuntoCommandHandler(
            contexto, new AlcanceDatosServiceFalso(clienteIds: [clienteEmpresarial.Id]), new AlmacenamientoQueNuncaSeDebeLlamar(),
            new RouterQueNuncaSeDebeLlamar(), opciones, contexto, contexto, contexto,
            new InstruccionTratamientoIaSiempreHabilitada(), new TenantActualFalso(_tenant), new CurrentUserServiceFalso(rol: rol), PresupuestoDePrueba());

        var resultado = await handler.Handle(new DetectarActualizacionDocumentoDesdeAdjuntoCommand(adjunto.Id), CancellationToken.None);

        resultado.EsExitoso.Should().Be(permitido);
        if (!permitido) resultado.Error.Codigo.Should().Be("Adjunto.NoEncontrado");
    }

    /// <summary>
    /// Aísla la guarda de descarga dentro del manejador. Consulta puede descargar el correo entrante,
    /// pero no el paquete documental. En MediatR la autorización de escritura bloquea antes ambas detecciones
    /// para Consulta (AutorizacionEscrituraBehaviorTests).
    /// </summary>
    [Theory]
    [InlineData("Consulta", DireccionMensaje.Saliente, false)]
    [InlineData("GestorCae", DireccionMensaje.Saliente, true)]
    [InlineData("Consulta", DireccionMensaje.Entrante, true)]
    public async Task El_manejador_exige_ademas_el_permiso_de_descarga_del_paquete_documental(
        string rol, DireccionMensaje direccion, bool permitido)
    {
        await using var contexto = CrearContexto();

        var clienteEmpresarial = Empresa.CrearComoCliente("Empresa de prueba S.L.", "B10380194", false, null, null);
        contexto.Empresas.Add(clienteEmpresarial);
        await contexto.SaveChangesAsync();

        var conversacion = new Conversacion("Visita de prueba");
        conversacion.AsignarCliente(clienteEmpresarial.Id);
        contexto.Conversaciones.Add(conversacion);
        await contexto.SaveChangesAsync();

        var mensaje = conversacion.AgregarMensaje(
            direccion, CanalConversacion.Correo, "talveg" + RemitentesSinEnvioReal.DominioReservado, "Paquete documental de la Visita");
        await contexto.SaveChangesAsync();

        var adjunto = new AdjuntoMensaje(mensaje.Id, "Paquete.zip", "application/zip", 1024, "adjuntos/paquete.zip");
        contexto.AdjuntosMensaje.Add(adjunto);
        await contexto.SaveChangesAsync();

        var handler = new DetectarActualizacionDocumentoDesdeAdjuntoCommandHandler(
            contexto, new AlcanceDatosServiceFalso(clienteIds: [clienteEmpresarial.Id]), new AlmacenamientoQueNuncaSeDebeLlamar(),
            new RouterQueNuncaSeDebeLlamar(), Options.Create(new ExtraccionDocumentoAdjuntoOptions { Activa = false }),
            contexto, contexto, contexto, new InstruccionTratamientoIaSiempreHabilitada(), new TenantActualFalso(_tenant),
            new CurrentUserServiceFalso(rol: rol), PresupuestoDePrueba());

        var resultado = await handler.Handle(new DetectarActualizacionDocumentoDesdeAdjuntoCommand(adjunto.Id), CancellationToken.None);

        resultado.EsExitoso.Should().Be(permitido);
        if (!permitido) resultado.Error.Codigo.Should().Be("Adjunto.NoEncontrado");
    }

    /// <summary>
    /// Auditoría del 2026-11-01 (OWASP API4:2023, ASVS 4.0.3 V12.1.1): con la extracción activa, el adjunto copiado a
    /// memoria sigue reservado mientras el router lo analiza, y la reserva se devuelve al terminar.
    /// </summary>
    [Fact]
    public async Task Con_la_extraccion_activa_la_reserva_sigue_viva_durante_el_analisis_y_se_devuelve_despues()
    {
        await using var contexto = CrearContexto();

        var adjunto = await SembrarAdjuntoParaLecturaAsync(contexto);

        var contenidoAdjunto = new byte[1000];
        "%PDF-1.7\n"u8.CopyTo(contenidoAdjunto);
        var presupuesto = new PresupuestoMemoriaDocumentos(
            Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);
        var router = new RouterQueAnotaElPresupuesto(presupuesto);
        var opciones = Options.Create(new ExtraccionDocumentoAdjuntoOptions { Activa = true });
        var handler = new DetectarActualizacionDocumentoDesdeAdjuntoCommandHandler(
            contexto, new AlcanceDatosServiceFalso(), new AlmacenamientoQueDevuelve(contenidoAdjunto),
            router, opciones, contexto, contexto, contexto,
            new InstruccionTratamientoIaSiempreHabilitada(), new TenantActualFalso(_tenant), new CurrentUserServiceFalso(rol: "GestorCae"), presupuesto);

        var resultado = await handler.Handle(new DetectarActualizacionDocumentoDesdeAdjuntoCommand(adjunto.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue("el router de la prueba falla a propósito después de anotar el presupuesto");
        resultado.Error.Codigo.Should().Be("Prueba.Fallo");
        router.ReservadoDuranteElAnalisis.Should().BeGreaterThanOrEqualTo(
            contenidoAdjunto.Length * LecturaAlmacenadaParaAnalisis.FactorMemoriaAnalisis,
            "el adjunto copiado a memoria no puede estar sin reserva mientras se analiza");
        presupuesto.Reservado.Should().Be(0, "terminado el análisis la reserva se devuelve");
    }

    /// <summary>Sin hueco para el análisis la query falla cerrada con la saturación transitoria: no llama al router y no deja nada reservado.</summary>
    [Fact]
    public async Task Con_la_extraccion_activa_y_sin_hueco_en_el_presupuesto_falla_cerrado_sin_llamar_al_router()
    {
        await using var contexto = CrearContexto();

        var adjunto = await SembrarAdjuntoParaLecturaAsync(contexto);

        var presupuesto = new PresupuestoMemoriaDocumentos(
            Options.Create(new OpcionesPresupuestoMemoriaDocumentos { MaximoBytes = 100_000, EsperaMaxima = TimeSpan.FromMilliseconds(50) }),
            TimeProvider.System);
        using var ocupado = await presupuesto.ReservarAsync(80_000);
        var opciones = Options.Create(new ExtraccionDocumentoAdjuntoOptions { Activa = true });
        var handler = new DetectarActualizacionDocumentoDesdeAdjuntoCommandHandler(
            contexto, new AlcanceDatosServiceFalso(), new AlmacenamientoQueDevuelve(new byte[10_000]),
            new RouterQueNuncaSeDebeLlamar(), opciones, contexto, contexto, contexto,
            new InstruccionTratamientoIaSiempreHabilitada(), new TenantActualFalso(_tenant), new CurrentUserServiceFalso(rol: "GestorCae"), presupuesto);

        var analizar = async () => await handler.Handle(new DetectarActualizacionDocumentoDesdeAdjuntoCommand(adjunto.Id), CancellationToken.None);

        await analizar.Should().ThrowExactlyAsync<PresupuestoMemoriaAgotadoException>();
        presupuesto.Reservado.Should().Be(80_000, "el rechazo no deja nada reservado");
    }

    [Fact]
    public async Task F05_rechaza_un_PDF_con_firma_incorrecta_sin_llamar_al_router()
    {
        await using var contexto = CrearContexto();
        var adjunto = await SembrarAdjuntoParaLecturaAsync(contexto);
        var opciones = Options.Create(new ExtraccionDocumentoAdjuntoOptions { Activa = true });
        var handler = new DetectarActualizacionDocumentoDesdeAdjuntoCommandHandler(
            contexto, new AlcanceDatosServiceFalso(), new AlmacenamientoQueDevuelve([0xFF, 0xD8, 0xFF]),
            new RouterQueNuncaSeDebeLlamar(), opciones, contexto, contexto, contexto,
            new InstruccionTratamientoIaSiempreHabilitada(), new TenantActualFalso(_tenant),
            new CurrentUserServiceFalso(rol: "GestorCae"), PresupuestoDePrueba());

        var resultado = await handler.Handle(new DetectarActualizacionDocumentoDesdeAdjuntoCommand(adjunto.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Adjunto.ArchivoNoValido");
    }

    private static async Task<AdjuntoMensaje> SembrarAdjuntoParaLecturaAsync(CaeManagerDbContext contexto)
    {
        var clienteEmpresarial = Empresa.CrearComoCliente("Empresa de prueba S.L.", "B10380194", false, null, null);
        contexto.Empresas.Add(clienteEmpresarial);
        await contexto.SaveChangesAsync();

        var conversacion = new Conversacion("Documentación recibida");
        conversacion.AsignarCliente(clienteEmpresarial.Id);
        contexto.Conversaciones.Add(conversacion);
        await contexto.SaveChangesAsync();

        var mensaje = conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "cliente@ejemplo.com", "Adjunto el certificado");
        await contexto.SaveChangesAsync();

        var adjunto = new AdjuntoMensaje(mensaje.Id, "certificado.pdf", "application/pdf", 1024, "adjuntos/certificado.pdf");
        contexto.AdjuntosMensaje.Add(adjunto);
        await contexto.SaveChangesAsync();

        return adjunto;
    }

    private static PresupuestoMemoriaDocumentos PresupuestoDePrueba() =>
        new(Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);

    private CaeManagerDbContext CrearContexto()
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }

    private class AlmacenamientoQueNuncaSeDebeLlamar : IFileStorageService
    {
        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("No debería llamarse con el kill switch apagado.");

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("No debería llamarse con el kill switch apagado.");

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("No debería llamarse con el kill switch apagado.");
    }

    private sealed class AlmacenamientoQueDevuelve(byte[] contenido) : IFileStorageService
    {
        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Esta prueba no guarda.");

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream>(new MemoryStream(contenido, writable: false));

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Esta prueba no borra.");
    }

    private sealed class RouterQueAnotaElPresupuesto(PresupuestoMemoriaDocumentos presupuesto) : CaeManager.Application.DocumentosIa.IDocumentAIRouterService
    {
        public long ReservadoDuranteElAnalisis { get; private set; }

        public Task<Result<CaeManager.Application.DocumentosIa.Common.ExtraccionEstructuradaDto>> ProcesarAsync(
            byte[] contenido, string nombreArchivo, string tipoEsperado, Guid? documentoId = null, CancellationToken cancellationToken = default, bool usarCache = true)
        {
            ReservadoDuranteElAnalisis = presupuesto.Reservado;
            return Task.FromResult(Result.Fallo<CaeManager.Application.DocumentosIa.Common.ExtraccionEstructuradaDto>(
                Error.Crear("Prueba.Fallo", "Fallo de prueba.")));
        }
    }

    private class RouterQueNuncaSeDebeLlamar : CaeManager.Application.DocumentosIa.IDocumentAIRouterService
    {
        public Task<Result<CaeManager.Application.DocumentosIa.Common.ExtraccionEstructuradaDto>> ProcesarAsync(
            byte[] contenido, string nombreArchivo, string tipoEsperado, Guid? documentoId = null, CancellationToken cancellationToken = default, bool usarCache = true) =>
            throw new InvalidOperationException("La consulta debía detenerse antes de llamar al router.");
    }

    /// <summary>Nivel 0 (DEC-33/REC-035) siempre abierto: esta suite prueba el kill switch de despliegue y el alcance de datos, no el gate.</summary>
    private sealed class InstruccionTratamientoIaSiempreHabilitada : IInstruccionTratamientoIaService
    {
        public Task<bool> EstaHabilitadaAsync(Guid tenantId, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class TenantActualFalso(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }
}
