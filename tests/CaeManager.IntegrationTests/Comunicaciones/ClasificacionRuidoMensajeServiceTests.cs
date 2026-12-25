using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Application.Documentos;
using CaeManager.Application.Reclamaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Reclamaciones;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Comunicaciones;

/// <summary>
/// Verifica el join real Postgres (ReclamacionDocumentalDocumento → Documento) que sustenta el
/// patrón "repetición de un pendiente ya reclamado formalmente" (ronda de reducción de ruido en
/// Comunicaciones) — la lógica de decisión pura ya está cubierta en Application.Tests, esto
/// confirma que la traducción de EF Core (Join/Contains) coincide.
/// </summary>
public class ClasificacionRuidoMensajeServiceTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();
    private Guid _clienteId;
    private Guid _trabajadorReclamadoId;
    private Guid _trabajadorSinReclamarId;
    private Guid _tipoDocumentoId;
    private Guid _documentoReclamadoId;

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();

        var cliente = Empresa.CrearComoCliente("Cliente Ruido Reclamado S.L.", "B10380194", false, null, null);
        var empresa = new Empresa("Empresa Ruido Reclamado S.L.", "B10380186");
        contexto.Empresas.Add(cliente);
        contexto.Empresas.Add(empresa);
        await contexto.SaveChangesAsync();

        var trabajadorReclamado = Trabajador.DeEmpresa(empresa.Id, "Ana", "García", "11111111H");
        var trabajadorSinReclamar = Trabajador.DeEmpresa(empresa.Id, "Luis", "Pérez", "22222222J");
        var tipoDocumento = new TipoDocumento("EPI", null, aplicaVencimientoAutomatico: false, 1, AmbitoAplicacion.Trabajador, requerido: RequisitoDocumental.Si);
        contexto.Trabajadores.AddRange(trabajadorReclamado, trabajadorSinReclamar);
        contexto.TiposDocumento.Add(tipoDocumento);
        await contexto.SaveChangesAsync();

        var hoy = DiaDeNegocio.Hoy();
        var documentoReclamado = Documento.DeTrabajador(trabajadorReclamado.Id, tipoDocumento.Id, hoy, VigenciaDocumento.VenceEl(hoy.AddMonths(6)));
        contexto.Documentos.Add(documentoReclamado);
        await contexto.SaveChangesAsync();

        var reclamacion = ReclamacionDocumental.ParaCliente(cliente.Id, Guid.NewGuid(), "cliente@ejemplo.com", DateTime.UtcNow, [documentoReclamado.Id]);
        contexto.ReclamacionesDocumentales.Add(reclamacion);
        await contexto.SaveChangesAsync();

        _clienteId = cliente.Id;
        _trabajadorReclamadoId = trabajadorReclamado.Id;
        _trabajadorSinReclamarId = trabajadorSinReclamar.Id;
        _tipoDocumentoId = tipoDocumento.Id;
        _documentoReclamadoId = documentoReclamado.Id;
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    private async Task<SugerenciaGestionCorreo> SembrarSugerenciaConDosItemsAsync()
    {
        await using var contexto = CrearContexto();

        var conversacion = new Conversacion("Notificación en bloque", _clienteId);
        contexto.Conversaciones.Add(conversacion);
        await contexto.SaveChangesAsync();

        var mensaje = conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "notificaciones@plataforma.com", "Aviso");
        await contexto.SaveChangesAsync();

        var sugerencia = new SugerenciaGestionCorreo(mensaje.Id, "Dos pendientes", 85);
        sugerencia.AgregarDetalle(_trabajadorReclamadoId, _tipoDocumentoId, 90, 90);
        sugerencia.AgregarDetalle(_trabajadorSinReclamarId, _tipoDocumentoId, 90, 90);
        contexto.SugerenciasGestionCorreo.Add(sugerencia);
        await contexto.SaveChangesAsync();

        return sugerencia;
    }

    [Fact]
    public async Task Marca_como_repeticion_solo_el_item_con_reclamacion_formal_previa()
    {
        var sugerencia = await SembrarSugerenciaConDosItemsAsync();
        var detalleReclamado = sugerencia.Detalles.Single(d => d.TrabajadorId == _trabajadorReclamadoId);
        var detalleSinReclamar = sugerencia.Detalles.Single(d => d.TrabajadorId == _trabajadorSinReclamarId);

        await using var contexto = CrearContexto();
        var servicio = CrearServicio(contexto);

        await servicio.ProcesarAsync(sugerencia, _clienteId, esNotificacionAutomatica: true);
        await contexto.SaveChangesAsync();

        var clasificaciones = await contexto.ClasificacionesRuidoDetalleGestion.ToListAsync();
        clasificaciones.Should().ContainSingle(c => c.DetalleSugerenciaGestionCorreoId == detalleReclamado.Id);
        clasificaciones.Should().NotContain(c => c.DetalleSugerenciaGestionCorreoId == detalleSinReclamar.Id);
    }

    /// <summary>
    /// «Pedir» un documento que falta (2026-10-04): la línea no tiene Documento, guarda el par (Trabajador, Tipo). La notificación de
    /// la plataforma que repite esa petición es una repetición igual que la de un documento que vencía, y la consulta no debe
    /// perder la línea por el join con Documentos.
    /// </summary>
    [Fact]
    public async Task Marca_como_repeticion_lo_que_se_reclamo_como_documento_que_faltaba()
    {
        await using (var siembra = CrearContexto())
        {
            siembra.ReclamacionesDocumentales.Add(ReclamacionDocumental.ParaCliente(
                _clienteId, Guid.NewGuid(), "cliente@ejemplo.com", DateTime.UtcNow, [],
                documentosQueFaltan: [new DocumentoQueFaltaPedido(_tipoDocumentoId, _trabajadorSinReclamarId)]));
            await siembra.SaveChangesAsync();
        }

        var sugerencia = await SembrarSugerenciaConDosItemsAsync();
        var detalleSinReclamar = sugerencia.Detalles.Single(d => d.TrabajadorId == _trabajadorSinReclamarId);

        await using var contexto = CrearContexto();
        await CrearServicio(contexto).ProcesarAsync(sugerencia, _clienteId, esNotificacionAutomatica: true);
        await contexto.SaveChangesAsync();

        var clasificaciones = await contexto.ClasificacionesRuidoDetalleGestion.ToListAsync();
        clasificaciones.Should().HaveCount(2, "el que vencía y el que faltaba: los dos se reclamaron formalmente");
        clasificaciones.Should().Contain(c => c.DetalleSugerenciaGestionCorreoId == detalleSinReclamar.Id);
    }

    /// <summary>
    /// Renovado el Documento que se reclamó, aquella reclamación ya está atendida: el aviso que llega después habla del
    /// Documento nuevo y no es una repetición.
    /// </summary>
    [Fact]
    public async Task No_marca_como_repeticion_lo_reclamado_cuyo_Documento_ya_se_renovo()
    {
        await RenovarElDocumentoReclamadoAsync();
        var sugerencia = await SembrarSugerenciaConDosItemsAsync();

        await using var contexto = CrearContexto();
        await CrearServicio(contexto).ProcesarAsync(sugerencia, _clienteId, esNotificacionAutomatica: true);
        await contexto.SaveChangesAsync();

        (await contexto.ClasificacionesRuidoDetalleGestion.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task La_lectura_cuenta_solo_las_lineas_vigentes_si_se_renueva_un_documento_durante_la_ingesta()
    {
        await using var ingesta = CrearContexto();
        var otroClienteEmpresarial = Empresa.CrearComoCliente("Otra empresa de prueba", "B10380202", false, null, null);
        ingesta.Empresas.Add(otroClienteEmpresarial);
        ingesta.ReclamacionesDocumentales.Add(ReclamacionDocumental.ParaCliente(
            otroClienteEmpresarial.Id, Guid.NewGuid(), "contacto@example.test", DateTime.UtcNow, [],
            documentosQueFaltan: [new DocumentoQueFaltaPedido(_tipoDocumentoId, _trabajadorReclamadoId)]));
        ingesta.ReclamacionesDocumentales.Add(ReclamacionDocumental.ParaCliente(
            _clienteId, Guid.NewGuid(), "contacto@example.test", DateTime.UtcNow, [],
            documentosQueFaltan: [new DocumentoQueFaltaPedido(_tipoDocumentoId, _trabajadorSinReclamarId)]));
        await ingesta.SaveChangesAsync();

        var sugerencia = await SembrarSugerenciaConDosItemsAsync();
        await CrearServicio(ingesta).ProcesarAsync(sugerencia, _clienteId, esNotificacionAutomatica: true);
        await RenovarElDocumentoReclamadoAsync();
        ingesta.ReclamacionesDocumentales.Add(ReclamacionDocumental.ParaCliente(
            _clienteId, Guid.NewGuid(), "contacto@example.test", DateTime.UtcNow.AddMinutes(1), [],
            documentosQueFaltan: [new DocumentoQueFaltaPedido(_tipoDocumentoId, _trabajadorReclamadoId)]));
        await ingesta.SaveChangesAsync();

        await using var lectura = CrearContexto();
        (await lectura.ClasificacionesRuidoDetalleGestion.CountAsync()).Should().Be(2);
        var pendiente = sugerencia.Detalles.Single(d => d.TrabajadorId == _trabajadorSinReclamarId);
        await ComprobarRepeticionEnListaYDetalleAsync(lectura, sugerencia.Id, pendiente.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Al_renovar_durante_la_ingesta_sigue_contando_otra_peticion_del_mismo_Trabajador_y_Tipo(
        bool sePidioComoDocumentoQueFaltaba)
    {
        await using var ingesta = CrearContexto();
        if (sePidioComoDocumentoQueFaltaba)
        {
            ingesta.ReclamacionesDocumentales.Add(ReclamacionDocumental.ParaCliente(
                _clienteId, Guid.NewGuid(), "contacto@example.test", DateTime.UtcNow, [],
                documentosQueFaltan: [new DocumentoQueFaltaPedido(_tipoDocumentoId, _trabajadorReclamadoId)]));
        }
        else
        {
            var hoy = DiaDeNegocio.Hoy();
            var otro = Documento.DeTrabajador(_trabajadorReclamadoId, _tipoDocumentoId, hoy, VigenciaDocumento.VenceEl(hoy.AddMonths(1)));
            ingesta.Documentos.Add(otro);
            ingesta.ReclamacionesDocumentales.Add(ReclamacionDocumental.ParaCliente(
                _clienteId, Guid.NewGuid(), "contacto@example.test", DateTime.UtcNow, [otro.Id]));
        }
        await ingesta.SaveChangesAsync();

        var sugerencia = await SembrarSugerenciaConDosItemsAsync();
        var detalle = sugerencia.Detalles.Single(d => d.TrabajadorId == _trabajadorReclamadoId);
        await CrearServicio(ingesta).ProcesarAsync(sugerencia, _clienteId, esNotificacionAutomatica: true);
        var lineaId = ingesta.ClasificacionesRuidoDetalleGestion.Local.Single().ReclamacionDocumentalDocumentoId;
        var origen = await ingesta.ReclamacionesDocumentalesDocumento.SingleAsync(l => l.Id == lineaId);
        origen.DocumentoId.Should().NotBeNull();
        await RenovarElDocumentoReclamadoAsync(origen.DocumentoId!.Value);
        await ingesta.SaveChangesAsync();

        await using var lectura = CrearContexto();
        var guardada = await lectura.ClasificacionesRuidoDetalleGestion.SingleAsync();
        guardada.ReclamacionDocumentalDocumentoId.Should().Be(lineaId);
        await ComprobarRepeticionEnListaYDetalleAsync(lectura, sugerencia.Id, detalle.Id);
    }

    private static async Task ComprobarRepeticionEnListaYDetalleAsync(
        IComunicacionesQueryContext comunicaciones, Guid sugerenciaId, Guid detalleId)
    {
        var repeticiones = await comunicaciones.ClasificacionesRuidoDetalleGestion
            .Select(c => c.DetalleSugerenciaGestionCorreoId)
            .ToListAsync();
        repeticiones.Should().ContainSingle().Which.Should().Be(detalleId);

        var repetidosEnLista = await comunicaciones.DetallesSugerenciaGestionCorreo
            .Where(d => d.SugerenciaGestionCorreoId == sugerenciaId && comunicaciones.ClasificacionesRuidoDetalleGestion
                .Any(c => c.DetalleSugerenciaGestionCorreoId == d.Id && !c.ConfirmadaManualmente))
            .Select(d => d.Id)
            .ToListAsync();
        repetidosEnLista.Should().BeEquivalentTo(repeticiones);
    }

    [Fact]
    public async Task En_una_misma_reclamacion_las_lineas_sin_renovar_siguen_siendo_repeticion()
    {
        await using (var siembra = CrearContexto())
        {
            var hoy = DiaDeNegocio.Hoy();
            var sinRenovar = Documento.DeTrabajador(_trabajadorSinReclamarId, _tipoDocumentoId, hoy, VigenciaDocumento.VenceEl(hoy.AddMonths(1)));
            siembra.Documentos.Add(sinRenovar);
            await siembra.SaveChangesAsync();

            siembra.ReclamacionesDocumentales.Add(ReclamacionDocumental.ParaCliente(
                _clienteId, Guid.NewGuid(), "cliente@ejemplo.com", DateTime.UtcNow, [_documentoReclamadoId, sinRenovar.Id]));
            await siembra.SaveChangesAsync();
        }

        await RenovarElDocumentoReclamadoAsync();
        var sugerencia = await SembrarSugerenciaConDosItemsAsync();
        var detalleSinRenovar = sugerencia.Detalles.Single(d => d.TrabajadorId == _trabajadorSinReclamarId);

        await using var contexto = CrearContexto();
        await CrearServicio(contexto).ProcesarAsync(sugerencia, _clienteId, esNotificacionAutomatica: true);
        await contexto.SaveChangesAsync();

        var clasificaciones = await contexto.ClasificacionesRuidoDetalleGestion.ToListAsync();
        clasificaciones.Should().ContainSingle().Which.DetalleSugerenciaGestionCorreoId.Should().Be(detalleSinRenovar.Id);
    }

    private async Task RenovarElDocumentoReclamadoAsync(Guid? documentoId = null)
    {
        await using var contexto = CrearContexto();
        var id = documentoId ?? _documentoReclamadoId;
        var anterior = await contexto.Documentos.SingleAsync(d => d.Id == id);
        var hoy = DiaDeNegocio.Hoy();
        var renovado = Documento.DeTrabajador(_trabajadorReclamadoId, _tipoDocumentoId, hoy, VigenciaDocumento.VenceEl(hoy.AddYears(1)));
        contexto.Documentos.Add(renovado);
        anterior.SustituirPor(renovado, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        await contexto.SaveChangesAsync();
    }

    [Fact]
    public async Task No_clasifica_nada_si_el_mensaje_no_es_notificacion_automatica()
    {
        var sugerencia = await SembrarSugerenciaConDosItemsAsync();

        await using var contexto = CrearContexto();
        var servicio = CrearServicio(contexto);

        await servicio.ProcesarAsync(sugerencia, _clienteId, esNotificacionAutomatica: false);
        await contexto.SaveChangesAsync();

        (await contexto.ClasificacionesRuidoDetalleGestion.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Primer_resumen_de_un_par_Cliente_Plataforma_se_registra_y_no_es_repeticion()
    {
        var proveedorPlataformaCaeId = Guid.NewGuid();

        await using var contexto = CrearContexto();
        var servicio = CrearServicio(contexto);

        var sinCambios = await servicio.ProcesarResumenAsync(
            _clienteId, proveedorPlataformaCaeId, new ResumenAgregadoGestionDto(Pendientes: 3, Vencidos: 1, Rechazados: 0));
        await contexto.SaveChangesAsync();

        sinCambios.Should().BeFalse();
        var registrado = await contexto.UltimosResumenesNotificacionPlataforma
            .SingleAsync(u => u.ClienteId == _clienteId && u.ProveedorPlataformaCaeId == proveedorPlataformaCaeId);
        registrado.Pendientes.Should().Be(3);
        registrado.Vencidos.Should().Be(1);
        registrado.Rechazados.Should().Be(0);
    }

    [Fact]
    public async Task Un_resumen_identico_al_anterior_se_marca_sin_cambios()
    {
        var proveedorPlataformaCaeId = Guid.NewGuid();
        var resumen = new ResumenAgregadoGestionDto(Pendientes: 5, Vencidos: 2, Rechazados: 1);

        await using (var contexto = CrearContexto())
        {
            await CrearServicio(contexto).ProcesarResumenAsync(_clienteId, proveedorPlataformaCaeId, resumen);
            await contexto.SaveChangesAsync();
        }

        await using var contextoSegundaVez = CrearContexto();
        var sinCambios = await CrearServicio(contextoSegundaVez).ProcesarResumenAsync(_clienteId, proveedorPlataformaCaeId, resumen);
        await contextoSegundaVez.SaveChangesAsync();

        sinCambios.Should().BeTrue();
    }

    [Fact]
    public async Task Un_resumen_con_contadores_distintos_al_anterior_no_es_repeticion_y_actualiza_el_registro()
    {
        var proveedorPlataformaCaeId = Guid.NewGuid();

        await using (var contexto = CrearContexto())
        {
            await CrearServicio(contexto).ProcesarResumenAsync(
                _clienteId, proveedorPlataformaCaeId, new ResumenAgregadoGestionDto(Pendientes: 5, Vencidos: 2, Rechazados: 1));
            await contexto.SaveChangesAsync();
        }

        await using var contextoSegundaVez = CrearContexto();
        var sinCambios = await CrearServicio(contextoSegundaVez).ProcesarResumenAsync(
            _clienteId, proveedorPlataformaCaeId, new ResumenAgregadoGestionDto(Pendientes: 6, Vencidos: 2, Rechazados: 1));
        await contextoSegundaVez.SaveChangesAsync();

        sinCambios.Should().BeFalse();
        var registrado = await contextoSegundaVez.UltimosResumenesNotificacionPlataforma
            .SingleAsync(u => u.ClienteId == _clienteId && u.ProveedorPlataformaCaeId == proveedorPlataformaCaeId);
        registrado.Pendientes.Should().Be(6);
    }

    private static ClasificacionRuidoMensajeService CrearServicio(CaeManagerDbContext contexto) =>
        new(contexto, contexto, new ClasificacionRuidoDetalleGestionRepository(contexto), new UltimoResumenNotificacionPlataformaRepository(contexto));

    private CaeManagerDbContext CrearContexto()
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }
}
