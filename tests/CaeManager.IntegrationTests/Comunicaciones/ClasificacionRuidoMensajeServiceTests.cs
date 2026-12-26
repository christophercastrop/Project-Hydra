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
        var documentoReclamado = Documento.DeTrabajador(trabajadorReclamado.Id, tipoDocumento.Id, hoy, VigenciaDocumento.VenceEl(hoy.AddMonths(1)));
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

    /// <summary>
    /// Una reclamación cuenta durante <see cref="ClasificacionRuidoMensajeService.DiasEnQueUnaReclamacionCuenta"/> días, tanto la
    /// de un Documento que existía como la de uno que faltaba.
    /// </summary>
    [Theory]
    [InlineData(5, true)]
    [InlineData(-5, false)]
    public async Task Una_reclamacion_deja_de_contar_como_repeticion_pasado_su_plazo(int minutosQueLeQuedan, bool esRepeticion)
    {
        var enviada = DateTime.UtcNow
            .AddDays(-ClasificacionRuidoMensajeService.DiasEnQueUnaReclamacionCuenta).AddMinutes(minutosQueLeQuedan);
        await using (var siembra = CrearContexto())
        {
            await siembra.ReclamacionesDocumentales.ExecuteUpdateAsync(s =>
                s.SetProperty(r => r.FechaEnvioUtc, enviada));
            siembra.ReclamacionesDocumentales.Add(ReclamacionDocumental.ParaCliente(
                _clienteId, Guid.NewGuid(), "contacto@example.test", enviada, [],
                documentosQueFaltan: [new DocumentoQueFaltaPedido(_tipoDocumentoId, _trabajadorSinReclamarId)]));
            await siembra.SaveChangesAsync();
        }
        var sugerencia = await SembrarSugerenciaConDosItemsAsync();

        await using var contexto = CrearContexto();
        await CrearServicio(contexto).ProcesarAsync(sugerencia, _clienteId, esNotificacionAutomatica: true);
        await contexto.SaveChangesAsync();

        (await contexto.ClasificacionesRuidoDetalleGestion.CountAsync()).Should().Be(esRepeticion ? 2 : 0);
    }

    /// <summary>
    /// Un documento que faltaba deja de faltar cuando hay uno operativo de ese Trabajador y Tipo. Si el que llegó se eliminó o
    /// es de otro Tipo, sigue faltando y el aviso repite lo reclamado.
    /// </summary>
    [Theory]
    [InlineData("llega", false)]
    [InlineData("se elimina", true)]
    [InlineData("es de otro Tipo", true)]
    public async Task Lo_que_faltaba_deja_de_contar_como_repeticion_cuando_llega(string caso, bool esRepeticion)
    {
        await using (var siembra = CrearContexto())
        {
            siembra.ReclamacionesDocumentales.Add(ReclamacionDocumental.ParaCliente(
                _clienteId, Guid.NewGuid(), "contacto@example.test", DateTime.UtcNow, [],
                documentosQueFaltan: [new DocumentoQueFaltaPedido(_tipoDocumentoId, _trabajadorSinReclamarId)]));
            var tipoId = _tipoDocumentoId;
            if (caso == "es de otro Tipo")
            {
                var otro = new TipoDocumento(
                    "Formación", null, aplicaVencimientoAutomatico: false, 1, AmbitoAplicacion.Trabajador, requerido: RequisitoDocumental.Si);
                siembra.TiposDocumento.Add(otro);
                await siembra.SaveChangesAsync();
                tipoId = otro.Id;
            }

            var hoy = DiaDeNegocio.Hoy();
            var llegado = Documento.DeTrabajador(_trabajadorSinReclamarId, tipoId, hoy, VigenciaDocumento.VenceEl(hoy.AddMonths(6)));
            siembra.Documentos.Add(llegado);
            await siembra.SaveChangesAsync();
            if (caso == "se elimina")
                await siembra.Documentos.Where(d => d.Id == llegado.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(d => d.EstaEliminado, true));
        }
        var sugerencia = await SembrarSugerenciaConDosItemsAsync();
        var loQueFaltaba = sugerencia.Detalles.Single(d => d.TrabajadorId == _trabajadorSinReclamarId).Id;

        await using var contexto = CrearContexto();
        await CrearServicio(contexto).ProcesarAsync(sugerencia, _clienteId, esNotificacionAutomatica: true);
        await contexto.SaveChangesAsync();

        (await contexto.ClasificacionesRuidoDetalleGestion.AnyAsync(c => c.DetalleSugerenciaGestionCorreoId == loQueFaltaba))
            .Should().Be(esRepeticion);
    }

    /// <summary>El aviso que llegó antes de la renovación repetía lo ya reclamado: renovar después no lo convierte en trabajo pendiente.</summary>
    [Fact]
    public async Task Renovar_despues_del_aviso_no_deshace_que_fuera_una_repeticion()
    {
        var sugerencia = await SembrarSugerenciaConDosItemsAsync();
        await using (var ingesta = CrearContexto())
        {
            await CrearServicio(ingesta).ProcesarAsync(sugerencia, _clienteId, esNotificacionAutomatica: true);
            await ingesta.SaveChangesAsync();
        }

        await RenovarElDocumentoReclamadoAsync();

        await using var lectura = CrearContexto();
        IComunicacionesQueryContext comunicaciones = lectura;
        var repetido = sugerencia.Detalles.Single(d => d.TrabajadorId == _trabajadorReclamadoId);
        (await comunicaciones.ClasificacionesRuidoDetalleGestion.Select(c => c.DetalleSugerenciaGestionCorreoId).ToListAsync())
            .Should().Equal(repetido.Id);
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

    /// <summary>
    /// Dar de alta otro Documento no sustituye al anterior y los dos quedan operativos. Es lo que hacen «Nuevo documento», la
    /// Subida masiva y la división de un PDF. Lo reclamado cuenta solo si no hay otro posterior del mismo Trabajador y Tipo.
    /// </summary>
    [Theory]
    [InlineData("posterior", false)]
    [InlineData("posterior y también vencido", false)]
    [InlineData("anterior a la reclamación", true)]
    [InlineData("posterior y eliminado", true)]
    [InlineData("de otro Tipo", true)]
    [InlineData("de otro Trabajador", true)]
    public async Task Lo_reclamado_deja_de_contar_como_repeticion_cuando_se_da_de_alta_otro_Documento(string caso, bool esRepeticion)
    {
        await using (var siembra = CrearContexto())
        {
            if (caso == "anterior a la reclamación")
                await siembra.ReclamacionesDocumentales.ExecuteUpdateAsync(s => s.SetProperty(r => r.FechaEnvioUtc, DateTime.UtcNow.AddMinutes(5)));
            var tipoId = _tipoDocumentoId;
            if (caso == "de otro Tipo")
            {
                var otroTipo = new TipoDocumento(
                    "Formación", null, aplicaVencimientoAutomatico: false, 1, AmbitoAplicacion.Trabajador, requerido: RequisitoDocumental.Si);
                siembra.TiposDocumento.Add(otroTipo);
                await siembra.SaveChangesAsync();
                tipoId = otroTipo.Id;
            }

            var hoy = DiaDeNegocio.Hoy();
            var otro = Documento.DeTrabajador(
                caso == "de otro Trabajador" ? _trabajadorSinReclamarId : _trabajadorReclamadoId, tipoId, hoy.AddYears(-1),
                VigenciaDocumento.VenceEl(caso == "posterior y también vencido" ? hoy.AddDays(-1) : hoy.AddYears(1)));
            siembra.Documentos.Add(otro);
            await siembra.SaveChangesAsync();
            if (caso == "posterior y eliminado")
                await siembra.Documentos.Where(d => d.Id == otro.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(d => d.EstaEliminado, true));
        }

        (await LoReclamadoEsRepeticionAsync()).Should().Be(esRepeticion);
    }

    /// <summary>Lo reclamado se resuelve también editando el mismo Documento: cuenta mientras se podría volver a reclamar.</summary>
    [Theory]
    [InlineData(EstadoVigenciaDocumento.VenceEnFecha, -10, true)]
    [InlineData(EstadoVigenciaDocumento.VenceEnFecha, 20, true)]
    [InlineData(EstadoVigenciaDocumento.VenceEnFecha, 365, false)]
    [InlineData(EstadoVigenciaDocumento.SinConfirmar, null, true)]
    [InlineData(EstadoVigenciaDocumento.NoCaduca, null, false)]
    public async Task Lo_reclamado_cuenta_como_repeticion_mientras_se_podria_volver_a_reclamar(
        EstadoVigenciaDocumento estado, int? diasHastaVencer, bool esRepeticion)
    {
        await using (var siembra = CrearContexto())
        {
            DateOnly? vence = diasHastaVencer is { } dias ? DiaDeNegocio.Hoy().AddDays(dias) : null;
            await siembra.Documentos.Where(d => d.Id == _documentoReclamadoId).ExecuteUpdateAsync(s => s
                .SetProperty(d => d.EstadoVigencia, estado).SetProperty(d => d.FechaVencimiento, vence));
        }

        (await LoReclamadoEsRepeticionAsync()).Should().Be(esRepeticion);
    }

    /// <summary>Lo que se reclamó a otro Cliente empresarial no explica un aviso de este, ni si existía ni si faltaba.</summary>
    [Fact]
    public async Task Lo_reclamado_a_otro_Cliente_empresarial_no_es_repeticion()
    {
        await using (var siembra = CrearContexto())
        {
            var otro = Empresa.CrearComoCliente("Otro Cliente S.L.", "B10380202", false, null, null);
            siembra.Empresas.Add(otro);
            await siembra.SaveChangesAsync();
            siembra.ReclamacionesDocumentales.Add(ReclamacionDocumental.ParaCliente(
                otro.Id, Guid.NewGuid(), "contacto@example.test", DateTime.UtcNow, [],
                documentosQueFaltan: [new DocumentoQueFaltaPedido(_tipoDocumentoId, _trabajadorSinReclamarId)]));
            await siembra.SaveChangesAsync();
            await siembra.ReclamacionesDocumentales.Where(r => r.ClienteId == _clienteId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ClienteId, otro.Id));
        }
        var sugerencia = await SembrarSugerenciaConDosItemsAsync();

        await using var contexto = CrearContexto();
        await CrearServicio(contexto).ProcesarAsync(sugerencia, _clienteId, esNotificacionAutomatica: true);
        await contexto.SaveChangesAsync();

        (await contexto.ClasificacionesRuidoDetalleGestion.CountAsync()).Should().Be(0);
    }

    private async Task<bool> LoReclamadoEsRepeticionAsync()
    {
        var sugerencia = await SembrarSugerenciaConDosItemsAsync();
        var reclamado = sugerencia.Detalles.Single(d => d.TrabajadorId == _trabajadorReclamadoId).Id;

        await using var contexto = CrearContexto();
        await CrearServicio(contexto).ProcesarAsync(sugerencia, _clienteId, esNotificacionAutomatica: true);
        await contexto.SaveChangesAsync();
        return await contexto.ClasificacionesRuidoDetalleGestion.AnyAsync(c => c.DetalleSugerenciaGestionCorreoId == reclamado);
    }

    private async Task RenovarElDocumentoReclamadoAsync()
    {
        await using var contexto = CrearContexto();
        var anterior = await contexto.Documentos.SingleAsync(d => d.Id == _documentoReclamadoId);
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
