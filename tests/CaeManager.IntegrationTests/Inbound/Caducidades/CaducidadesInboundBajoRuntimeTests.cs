using System.Threading.Channels;
using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Inbound.Comercial;
using CaeManager.Application.Inbound.ConfiguracionTenant;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.BandejaSalida;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Soporte;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.BandejaSalida;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Inbound.Caducidades;
using CaeManager.Infrastructure.Inbound.Cumplimiento;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.ContextoRls;
using CaeManager.Infrastructure.Persistence.Seed;
using CaeManager.IntegrationTests.Arranque;
using CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Caducidades;

/// <summary>
/// Servicio diario de caducidades de Inbound (IN-42) sobre <see cref="ArnesDeArranqueRuntime"/>: conecta como
/// <c>cae_app_runtime</c> con la RLS forzada y los interceptores reales. Los servicios se componen a mano en
/// <see cref="CrearArnesAsync"/>. Dos Tenants TCE con la cadena C-1 encendida (X e Y), cada uno con sus datos, y un tercero (Z)
/// con documentos vencidos pero la cadena apagada. Los hechos se verifican como propietario y la confirmación como runtime.
/// <b>Solo corre en CI</b> (suite de integración).
/// </summary>
public class CaducidadesInboundBajoRuntimeTests
{
    private DateOnly Hoy { get; set; }
    private DateTimeOffset Ahora => new(Hoy.ToDateTime(new TimeOnly(10, 0), DateTimeKind.Utc));

    private readonly Tenant _tenantX = new("Tenant TCE X");
    private readonly Tenant _tenantY = new("Tenant TCE Y");
    private readonly Tenant _tenantZ = new("Tenant TCE Z con la cadena apagada");
    private readonly Tenant _tec = new("Tenant TEC de prueba");
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly RelojFijo _reloj = new();

    private readonly Dictionary<Guid, Guid> _contratoPorTenant = [];
    private Guid _evidenciaX;

    [Fact]
    public async Task Cada_Tenant_emite_solo_los_hechos_de_sus_propios_contratos_y_el_apagado_no_emite_nada()
    {
        await using var arnes = await CrearArnesAsync();

        var resultados = await Servicio(arnes).ProcesarAsync(CancellationToken.None);

        // Lo que dice el emisor antes de leer la bandeja: si falla aquí, no calculó (o falló el Tenant); si falla abajo, no se guardó.
        resultados.Should().ContainKey(_tenantZ.Id).WhoseValue.CadenaApagada.Should().BeTrue();
        foreach (var tenant in new[] { _tenantX, _tenantY })
        {
            resultados.Should().ContainKey(tenant.Id, "la pasada del Tenant no falló")
                .WhoseValue.Should().Be(new ResultadoEmisionCaducidades(false, 1, 1, 0));
        }

        foreach (var tenant in new[] { _tenantX, _tenantY })
        {
            (await ContarAsync(arnes, tenant.Id, DocumentoCaducado.TipoEstable)).Should().Be(1, "un seguro caducado");
            (await ContarAsync(arnes, tenant.Id, DocumentoPorVencer.TipoEstable)).Should().Be(1, "una formación que vence dentro de 30 días");
            (await AgregadosAsync(arnes, tenant.Id)).Should().OnlyContain(a => a == _contratoPorTenant[tenant.Id],
                "ningún hecho refiere al contrato de otro Tenant");
        }

        (await ContarAsync(arnes, _tenantZ.Id, null)).Should().Be(0, "la cadena C-1 de Z está apagada");
    }

    [Fact]
    public async Task Sin_asignacion_solo_se_emiten_las_caducidades_de_Empresa()
    {
        var trabajador = Guid.NewGuid();
        await using var arnes = await CrearArnesAsync(trabajadorDeX: trabajador);

        var resultados = await Servicio(arnes).ProcesarAsync(CancellationToken.None);

        resultados.Should().ContainKey(_tenantX.Id).WhoseValue.Should().Be(new ResultadoEmisionCaducidades(false, 1, 1, 0));
        (await EventosAsync(arnes, _tenantX.Id)).Should().NotContain(e => e.Payload.Contains(trabajador.ToString()));
    }

    [Fact]
    public async Task La_lectura_fallida_no_emite_ni_la_parte_de_Empresa_y_el_reintento_incluye_la_confirmada()
    {
        var empresa = new Empresa("Montajes", "B10380194");
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Pilar", "Gil", "12345678Z");
        var fallar = true;
        await using var arnes = await CrearArnesAsync(trabajadorDeX: trabajador.Id, configurar: s =>
            s.AddScoped<IEvidenciasInboundQueryContext>(sp =>
            {
                var db = sp.GetRequiredService<CaeManagerDbContext>();
                return fallar && AmbitoTenantExplicito.TenantIdActual == _tenantX.Id ? new LecturaFallida(db) : db;
            }));
        await AsignarAsync(arnes, trabajador, empresa);
        (await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(arnes.CadenaPropietario, _tec.Id)).Should().Be(1);
        var servicio = Servicio(arnes);

        var primera = await servicio.ProcesarAsync(default);
        primera.Should().NotContainKey(_tenantX.Id).And.ContainKey(_tenantY.Id);
        (await EventosAsync(arnes, _tenantX.Id)).Should().BeEmpty();
        fallar = false;
        _reloj.Avanzar(TimeSpan.FromMinutes(4));
        (await servicio.ProcesarAsync(default)).Should().NotContainKey(_tenantX.Id);
        _reloj.Avanzar(TimeSpan.FromMinutes(1));
        (await servicio.ProcesarAsync(default))[_tenantX.Id].Should().Be(new ResultadoEmisionCaducidades(false, 2, 1, 0));
        (await EventosAsync(arnes, _tenantX.Id, DocumentoCaducado.TipoEstable))
            .Should().ContainSingle(e => e.Payload.Contains(trabajador.Id.ToString()));
        (await servicio.ProcesarAsync(default)).Should().NotContainKey(_tenantX.Id);
    }

    private sealed class LecturaFallida(IEvidenciasInboundQueryContext datos) : IEvidenciasInboundQueryContext
    {
        public IQueryable<EvidenciaInbound> EvidenciasInbound => datos.EvidenciasInbound;

        public ConfirmarLoteCaducidades EvidenciasDeTrabajadoresParaCaducidades(DateOnly dia) =>
            (_, _) => throw new InvalidOperationException("Fallo simulado de la lectura de confirmaciones.");
    }

    [Fact]
    public async Task Una_firma_y_una_expansion_por_contrato_y_Tenant_TEC_para_todo_el_lote()
    {
        var empresa = new Empresa("Montajes", "B10380194");
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Pilar", "Gil", "12345678Z");
        await using var arnes = await CrearArnesAsync(trabajadorDeX: trabajador.Id);
        await AsignarAsync(arnes, trabajador, empresa);
        (await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(arnes.CadenaPropietario, _tec.Id)).Should().Be(1);
        await using var otro = DatosDePrueba(arnes, _tenantY.Id);
        var ajena = await otro.EvidenciasInbound.Select(e => e.Id).FirstAsync();
        await using var datos = DatosDePrueba(arnes, _tenantX.Id);
        var primera = await datos.EvidenciasInbound.SingleAsync(e => e.Id == _evidenciaX);
        for (var i = 1; i < 128; i++)
            datos.EvidenciasInbound.Add(EvidenciaInbound.Registrar(
                new(primera.ContratoAccesoId, _tec.Id, Guid.NewGuid(), Guid.NewGuid()), primera.TipoDocumentoId,
                new(trabajador.Id, "Pilar", "12345678Z"), Hoy.AddMonths(-1), Hoy.AddDays(-2), false, null,
                new($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)), _usuario, Ahora.UtcDateTime));
        await datos.SaveChangesAsync();
        var ids = await datos.EvidenciasInbound.Where(e => e.TrabajadorOrigenId == trabajador.Id).Select(e => e.Id).ToArrayAsync();
        ids.Should().HaveCount(128);

        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        using var tenant = AmbitoTenantExplicito.Establecer(_tenantX.Id);
        await using var transaccion = await datos.Database.BeginTransactionAsync();
        // Solo la identidad propietaria habilita el contador local. La consulta real sigue bajo runtime.
        await datos.Database.ExecuteSqlRawAsync("SET LOCAL track_functions = 'all'; SET LOCAL ROLE cae_app_runtime");
        var conexion = (NpgsqlConnection)datos.Database.GetDbConnection();
        await FirmarAsync(conexion, new(_tenantX.Id, null, null, OrigenContextoRls.Ambito));
        var confirmar = ((IEvidenciasInboundQueryContext)datos).EvidenciasDeTrabajadoresParaCaducidades(Hoy);
        (await confirmar([.. ids, ajena, ids[0]], default)).Should().BeEquivalentTo(ids);

        foreach (var funcion in new[] { "app_inbound_evidencias_confirmadas_para_caducidades",
            "app_contexto_validado", "app_inbound_trabajadores_del_contrato" })
        {
            await using var contar = new NpgsqlCommand(
                "SELECT calls FROM pg_stat_xact_user_functions WHERE schemaname = 'public' AND funcname = @nombre", conexion);
            contar.Parameters.AddWithValue("nombre", funcion);
            (await contar.ExecuteScalarAsync()).Should().Be(1L, funcion);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_lote_de_dos_contratos_del_mismo_Centro_coincide_con_la_consulta_por_fila(bool mismoTenantTec)
    {
        var empresa = new Empresa("Montajes", "B10380194");
        var pilar = Trabajador.DeEmpresa(empresa.Id, "Pilar", "Gil", "12345678Z");
        await using var arnes = await CrearArnesAsync(trabajadorDeX: pilar.Id);
        await AsignarAsync(arnes, pilar, empresa);
        await using var tce = DatosDePrueba(arnes, _tenantX.Id);
        var primero = await tce.ContratosAcceso.SingleAsync();
        var empresaSegunda = primero.EmpresaContratistaId;
        var tenantSegundo = mismoTenantTec ? _tec : new Tenant("Segundo Tenant TEC");
        await using var tec = DatosDePrueba(arnes, tenantSegundo.Id);
        var empresaDeAna = empresa.Id;
        if (!mismoTenantTec)
        {
            tce.Tenants.Add(tenantSegundo);
            var otra = Empresa.CrearComoContraparte("Cimentaciones Cinca", "B10380210");
            tce.Empresas.Add(otra);
            await tce.SaveChangesAsync();
            empresaSegunda = otra.Id;
            var propia = new Empresa("Cimentaciones Cinca", "B10380210");
            tec.Empresas.Add(propia);
            await tec.SaveChangesAsync();
            empresaDeAna = propia.Id;
        }
        var segundo = ContratoAcceso.Crear(primero.ClienteEmpresarialId, primero.CentroId, empresaSegunda, primero.FechaInicio, null, null);
        segundo.VincularTenantContratista(tenantSegundo.Id);
        tce.ContratosAcceso.Add(segundo);
        await tce.SaveChangesAsync();

        var ana = Trabajador.DeEmpresa(empresaDeAna, "Ana", "Gil", "00000000T");
        tec.Trabajadores.Add(ana);
        await tec.SaveChangesAsync();
        tec.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
            _tenantX.Id, segundo.Id, segundo.CentroId, ana.Id, _usuario, DateTime.UtcNow));
        await tec.SaveChangesAsync();
        foreach (var tenantId in new[] { _tec.Id, tenantSegundo.Id }.Distinct())
            (await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(arnes.CadenaPropietario, tenantId))
                .Should().Be(mismoTenantTec ? 2 : 1);

        var tipo = (await tce.EvidenciasInbound.SingleAsync(e => e.Id == _evidenciaX)).TipoDocumentoId;
        EvidenciaInbound Copia(Guid origen, EvidenciaInbound.Sujeto sujeto) => EvidenciaInbound.Registrar(
            new(segundo.Id, origen, Guid.NewGuid(), Guid.NewGuid()), tipo, sujeto, Hoy.AddMonths(-1), Hoy.AddDays(-2),
            false, null, new($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)), _usuario, Ahora.UtcDateTime);
        var deAna = Copia(tenantSegundo.Id, new(ana.Id, "Ana", "00000000T"));
        var sinConfirmar = Copia(_tec.Id, new(pilar.Id, "Pilar", "12345678Z"));
        tce.EvidenciasInbound.AddRange(deAna, sinConfirmar);
        await tce.SaveChangesAsync();

        Guid[] ids = [_evidenciaX, deAna.Id, sinConfirmar.Id];
        var porFila = new List<Guid>();
        await using var runtime = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(arnes.CadenaPropietario));
        await runtime.OpenAsync();
        foreach (var id in ids)
            if (await ConsultarAsync(runtime, id, new(_tenantX.Id, null, null, OrigenContextoRls.Ambito)))
                porFila.Add(id);
        porFila.Should().BeEquivalentTo([_evidenciaX, deAna.Id], "Pilar solo está confirmada en el primer contrato y Ana en el segundo");

        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        using var tenant = AmbitoTenantExplicito.Establecer(_tenantX.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var confirmar = ambito.ServiceProvider.GetRequiredService<IEvidenciasInboundQueryContext>()
            .EvidenciasDeTrabajadoresParaCaducidades(Hoy);
        (await confirmar(ids, default)).Should().BeEquivalentTo(porFila);
    }

    [Fact]
    public async Task La_pasada_de_ayer_incluye_el_ultimo_dia_del_contrato_y_rechaza_dias_fuera_del_margen()
    {
        // Si cambió el día de Madrid, «ayer» pasó a ser anteayer. Repetir con una base y una siembra nuevas.
        if (!await ComprobarMargenDeMadridAsync())
            (await ComprobarMargenDeMadridAsync()).Should().BeTrue("el segundo intento debe transcurrir en un solo día de Madrid");
    }

    private async Task<bool> ComprobarMargenDeMadridAsync()
    {
        var empresa = new Empresa("Montajes", "B10380194");
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Pilar", "Gil", "12345678Z");
        await using var arnes = await CrearArnesAsync(trabajadorDeX: trabajador.Id);
        await AsignarAsync(arnes, trabajador, empresa);
        (await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(arnes.CadenaPropietario, _tec.Id)).Should().Be(1);
        await using var datos = DatosDePrueba(arnes, _tenantX.Id);
        var ayer = Hoy.AddDays(-1);
        await datos.ContratosAcceso.ExecuteUpdateAsync(s => s.SetProperty(c => c.FechaFin, ayer));
        _reloj.Avanzar(TimeSpan.FromDays(-1));
        var pasada = await Servicio(arnes).ProcesarAsync(default);

        await using var runtime = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(arnes.CadenaPropietario));
        await runtime.OpenAsync();
        var firmado = new ContextoSesionRls(_tenantX.Id, null, null, OrigenContextoRls.Ambito);
        var vigenteHoy = await ConsultarAsync(runtime, _evidenciaX, firmado, dia: Hoy);
        var anteayer = await Assert.ThrowsAsync<PostgresException>(() => ConsultarAsync(runtime, _evidenciaX, firmado, dia: Hoy.AddDays(-2)));
        var manana = await Record.ExceptionAsync(() => ConsultarAsync(runtime, _evidenciaX, firmado, dia: Hoy.AddDays(1)));
        if (await HoyEnMadridAsync(datos) != Hoy)
            return false;

        pasada[_tenantX.Id].Caducados.Should().Be(2, "ayer contaban la Empresa y el Trabajador");
        vigenteHoy.Should().BeFalse();
        anteayer.SqlState.Should().Be(PostgresErrorCodes.InvalidParameterValue);
        manana.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be(PostgresErrorCodes.InvalidParameterValue);
        return true;
    }

    [Fact]
    public async Task Solo_cuenta_la_confirmacion_vigente_del_Trabajador_del_contrato_y_del_Tenant_TCE_firmado()
    {
        var empresa = new Empresa("Montajes", "B10380194");
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Pilar", "Gil", "12345678Z");
        await using var arnes = await CrearArnesAsync(trabajadorDeX: trabajador.Id);
        await AsignarAsync(arnes, trabajador, empresa);
        var firmado = new ContextoSesionRls(_tenantX.Id, null, null, OrigenContextoRls.Ambito);
        await using var runtime = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(arnes.CadenaPropietario));
        await runtime.OpenAsync();
        (await ConsultarAsync(runtime, _evidenciaX, firmado)).Should().BeFalse("la asignación está pendiente");
        (await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(arnes.CadenaPropietario, _tec.Id)).Should().Be(1);
        (await ConsultarAsync(runtime, _evidenciaX, firmado)).Should().BeTrue();
        (await ConsultarAsync(runtime, _evidenciaX, firmado with { TenantId = _tenantY.Id })).Should().BeFalse();
        (await ConsultarAsync(runtime, Guid.NewGuid(), firmado)).Should().BeFalse();

        // Cada cambio parte de la misma confirmación válida. Solo la siembra usa la identidad propietaria.
        await using var tce = DatosDePrueba(arnes, _tenantX.Id);
        await using var tec = DatosDePrueba(arnes, _tec.Id);
        var ahora = DateTime.UtcNow;
        var hoy = Hoy;
        var ayer = hoy.AddDays(-1);
        var manana = hoy.AddDays(1);
        var evidencia = tce.EvidenciasInbound.Where(e => e.Id == _evidenciaX);
        var contrato = tce.ContratosAcceso;
        var participacion = tce.ParticipacionesContratoAcceso;
        var linea = tce.ProductosContratados;
        var asignacion = tec.AsignacionesTrabajadorContratoAcceso;
        await ComprobarAsync(tec, "asignación rechazada", () => asignacion.ExecuteUpdateAsync(s => s
            .SetProperty(a => a.Estado, EstadoAsignacionTrabajadorContrato.Rechazada).SetProperty(a => a.DecididaEnUtc, ahora)));
        await ComprobarAsync(tec, "asignación retirada", () => asignacion.ExecuteUpdateAsync(s => s
            .SetProperty(a => a.RetiradaPorUsuarioId, _usuario).SetProperty(a => a.RetiradaEnUtc, ahora)));
        await ComprobarAsync(tec, "Trabajador de baja", () => tec.Trabajadores.ExecuteUpdateAsync(s => s
            .SetProperty(t => t.EstaEliminado, true)));
        await ComprobarAsync(tec, "Trabajador anonimizado", () => tec.Trabajadores.ExecuteUpdateAsync(s => s
            .SetProperty(t => t.AnonimizadoEnUtc, ahora)));
        await ComprobarAsync(tce, "evidencia de baja", () => evidencia.ExecuteUpdateAsync(s => s.SetProperty(e => e.EstaEliminado, true)));
        await ComprobarAsync(tce, "otro Trabajador", () => evidencia.ExecuteUpdateAsync(s => s.SetProperty(e => e.TrabajadorOrigenId, _usuario)));
        // La confirmación por sí sola no acredita la Participación del Tenant TEC de procedencia.
        await using var otroTec = DatosDePrueba(arnes, _tenantY.Id);
        var empresaAjena = (await otroTec.ContratosAcceso.SingleAsync()).EmpresaContratistaId;
        var otro = Trabajador.DeEmpresa(empresaAjena, "Ana", "Gil", "00000000T");
        otroTec.Trabajadores.Add(otro);
        await otroTec.SaveChangesAsync();
        var deX = await contrato.SingleAsync();
        otroTec.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
            _tenantX.Id, deX.Id, deX.CentroId, otro.Id, _usuario, ahora));
        await otroTec.SaveChangesAsync();
        (await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(arnes.CadenaPropietario, _tenantY.Id)).Should().Be(1);
        await ComprobarAsync(tce, "otro Tenant TEC sin Participación", () => evidencia.ExecuteUpdateAsync(s => s
            .SetProperty(e => e.TenantOrigenId, _tenantY.Id).SetProperty(e => e.TrabajadorOrigenId, otro.Id)));
        await ComprobarAsync(tce, "Centro de baja", () => tce.Centros.ExecuteUpdateAsync(s => s.SetProperty(c => c.EstaEliminado, true)));
        await ComprobarAsync(tce, "contrato de baja", () => contrato.ExecuteUpdateAsync(s => s.SetProperty(c => c.EstaEliminado, true)));
        await ComprobarAsync(tce, "contrato suspendido", () => contrato.ExecuteUpdateAsync(s => s.SetProperty(c => c.Estado, EstadoContratoAcceso.Suspendido)));
        await ComprobarAsync(tce, "inicio futuro", () => contrato.ExecuteUpdateAsync(s => s.SetProperty(c => c.FechaInicio, manana)));
        await ComprobarAsync(tce, "fin pasado", () => contrato.ExecuteUpdateAsync(s => s.SetProperty(c => c.FechaFin, ayer)));
        await ComprobarAsync(tce, "cierre pasado", () => contrato.ExecuteUpdateAsync(s => s.SetProperty(c => c.FechaCierreReal, ayer)));
        await ComprobarAsync(tce, "último día incluido", () => contrato.ExecuteUpdateAsync(s => s
            .SetProperty(c => c.FechaInicio, hoy).SetProperty(c => c.FechaFin, hoy).SetProperty(c => c.FechaCierreReal, hoy)), true);
        await ComprobarAsync(tce, "Participación de baja", () => participacion.ExecuteUpdateAsync(s => s.SetProperty(p => p.EstaEliminado, true)));
        await ComprobarAsync(tce, "alta futura", () => participacion.ExecuteUpdateAsync(s => s.SetProperty(p => p.FechaAlta, manana)));
        foreach (var retirada in new[] { hoy, manana })
            await ComprobarAsync(tce, $"retirada de la Participación el {retirada}", () => participacion.ExecuteUpdateAsync(s => s
                .SetProperty(p => p.Estado, EstadoParticipacionContrato.Retirada).SetProperty(p => p.FechaRetirada, retirada)
                .SetProperty(p => p.RetiradaPorUsuarioId, _usuario).SetProperty(p => p.RetiradaEnUtc, ahora)), retirada == manana);
        await ComprobarAsync(tce, "línea de baja", () => linea.ExecuteUpdateAsync(s => s.SetProperty(p => p.EstaEliminado, true)));
        await ComprobarAsync(tce, "línea futura", () => linea.ExecuteUpdateAsync(s => s.SetProperty(p => p.VigenteDesdeUtc, ahora.AddDays(1))));
        await ComprobarAsync(tce, "línea Outbound", () => linea.ExecuteUpdateAsync(s => s.SetProperty(p => p.Linea, LineaProductoContratado.OutboundGestionPropia)));
        await ComprobarAsync(tce, "línea finalizada", () => linea.ExecuteUpdateAsync(s => s
            .SetProperty(p => p.Estado, EstadoProductoContratado.Finalizado).SetProperty(p => p.VigenteHastaUtc, ahora)));
        await ComprobarAsync(tce, "configuración de baja", () => tce.ConfiguracionesInboundTenant.ExecuteUpdateAsync(s => s
            .SetProperty(c => c.EstaEliminado, true)));
        foreach (var modo in new[] { ModoCadena.SoloProponer, ModoCadena.Apagada })
            await ComprobarAsync(tce, $"C-1 en {modo}", () => tce.ConfiguracionesInboundTenant.ExecuteUpdateAsync(s => s
                .SetProperty(c => c.ModoDocumentoCaducado, modo)), modo == ModoCadena.SoloProponer);
        (await ConsultarAsync(runtime, _evidenciaX, firmado)).Should().BeTrue();

        async Task ComprobarAsync(CaeManagerDbContext db, string caso, Func<Task<int>> cambiar, bool esperada = false)
        {
            await using var transaccion = await db.Database.BeginTransactionAsync();
            (await cambiar()).Should().Be(1, caso);
            await db.Database.ExecuteSqlRawAsync("SET LOCAL ROLE cae_app_runtime");
            var conexion = (NpgsqlConnection)db.Database.GetDbConnection();
            (await ConsultarAsync(conexion, _evidenciaX, firmado)).Should().Be(esperada, caso);
            await transaccion.RollbackAsync();
        }
    }

    [Fact]
    public async Task Solo_el_ambito_firmado_sin_usuario_puede_consultar_y_el_adaptador_exige_el_Actor_Sistema()
    {
        await using var arnes = await CrearArnesAsync();
        using var ambito = arnes.Servicios.CreateScope();
        var datos = ambito.ServiceProvider.GetRequiredService<IEvidenciasInboundQueryContext>();
        using (AmbitoActorAuditoria.EstablecerSistema())
            FluentActions.Invoking(() => datos.EvidenciasDeTrabajadoresParaCaducidades(Hoy)).Should().Throw<InvalidOperationException>();
        using var tenant = AmbitoTenantExplicito.Establecer(_tenantX.Id);
        using (AmbitoActorAuditoria.EstablecerIntegracionExterna())
            FluentActions.Invoking(() => datos.EvidenciasDeTrabajadoresParaCaducidades(Hoy)).Should().Throw<InvalidOperationException>();
        using (AmbitoActorAuditoria.EstablecerSistema())
        {
            var confirmar = datos.EvidenciasDeTrabajadoresParaCaducidades(Hoy);
            (await confirmar([Guid.NewGuid()], default)).Should().BeEmpty();
            using var otroTenant = AmbitoTenantExplicito.Establecer(_tenantY.Id);
            await Assert.ThrowsAsync<InvalidOperationException>(() => confirmar([Guid.NewGuid()], default));
        }

        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(arnes.CadenaPropietario));
        await conexion.OpenAsync();
        await using var sinFirma = new NpgsqlCommand("SELECT public.app_inbound_evidencias_confirmadas_para_caducidades(NULL, NULL)", conexion);
        var ausente = await Assert.ThrowsAsync<PostgresException>(() => sinFirma.ExecuteScalarAsync());
        ausente.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);

        await using var capas = new NpgsqlCommand(
            "SELECT count(*) FROM public.app_inbound_capas_de_proceso(ARRAY[]::uuid[], ARRAY[]::uuid[])", conexion);
        (await Assert.ThrowsAsync<PostgresException>(() => capas.ExecuteScalarAsync())).SqlState
            .Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        var valido = new ContextoSesionRls(_tenantX.Id, null, null, OrigenContextoRls.Ambito);
        await FirmarAsync(conexion, valido with { UsuarioId = _usuario, Origen = OrigenContextoRls.Peticion });
        (await Assert.ThrowsAsync<PostgresException>(() => capas.ExecuteScalarAsync())).SqlState
            .Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        await FirmarAsync(conexion, valido);
        (await capas.ExecuteScalarAsync()).Should().Be(0L);
        var id = Guid.NewGuid();
        (await ConsultarAsync(conexion, id, valido)).Should().BeFalse();
        foreach (var contexto in new[]
        {
            valido with { UsuarioId = _usuario, Origen = OrigenContextoRls.Peticion },
            valido with { UsuarioId = _usuario },
            valido with { TenantId = null },
            valido with { Origen = OrigenContextoRls.Sellado },
            valido with { Origen = OrigenContextoRls.Anonimo }
        })
        {
            var error = await FluentActions.Awaiting(() => ConsultarAsync(conexion, id, contexto)).Should().ThrowAsync<PostgresException>();
            error.Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        }
        var manipulada = await FluentActions.Awaiting(() => ConsultarAsync(conexion, id, valido, manipular: true))
            .Should().ThrowAsync<PostgresException>();
        manipulada.Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    private async Task<bool> ConsultarAsync(NpgsqlConnection conexion, Guid evidencia, ContextoSesionRls contexto,
        bool manipular = false, DateOnly? dia = null)
    {
        await FirmarAsync(conexion, contexto, manipular);
        await using var leer = new NpgsqlCommand("SELECT public.app_inbound_evidencias_confirmadas_para_caducidades(@ids, @dia)", conexion);
        leer.Parameters.AddWithValue("ids", new[] { evidencia });
        leer.Parameters.AddWithValue("dia", dia ?? Hoy);
        return ((Guid[])(await leer.ExecuteScalarAsync())!).Contains(evidencia);
    }

    private static async Task FirmarAsync(NpgsqlConnection conexion, ContextoSesionRls contexto, bool manipular = false)
    {
        var token = (await BaseDatosPostgresDePruebas.FirmanteContextoRls.FirmarAsync(conexion, contexto, default)).Token;
        token.Should().NotBeNullOrEmpty();
        if (manipular)
            token = token[..^1] + (token[^1] == '0' ? "1" : "0");
        await using var preparar = new NpgsqlCommand("SELECT set_config('app.contexto', @token, false)", conexion);
        preparar.Parameters.AddWithValue("token", token);
        await preparar.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Con_la_cadena_apagada_se_publica_el_recalculo_una_vez_por_dia()
    {
        var publicaciones = 0;
        await using var arnes = await CrearArnesAsync(configurar: s =>
        {
            s.AddScoped<PublicadorCumplimientoInbound>();
            s.AddScoped<IClavesDeBandejaSalida>(sp => new ClavesConObservador(
                new ClavesDeBandejaSalida(sp.GetRequiredService<CaeManagerDbContext>()), tipo =>
                {
                    if (tipo == RecalcularCumplimientoInbound.TipoEstable && AmbitoTenantExplicito.TenantIdActual == _tenantZ.Id)
                        publicaciones++;
                }));
        });
        var servicio = Servicio(arnes);
        var contrato = _contratoPorTenant[_tenantZ.Id];

        await servicio.ProcesarAsync(CancellationToken.None);
        await servicio.ProcesarAsync(CancellationToken.None);

        publicaciones.Should().Be(1);
        var primerDia = await EventosAsync(arnes, _tenantZ.Id, RecalcularCumplimientoInbound.TipoEstable);
        primerDia.Should().ContainSingle().Which.ClaveIdempotencia.Should().Be($"dia:exigencia-04:{Hoy.DayNumber}:{contrato:N}");

        var diaSiguiente = Hoy.AddDays(1);
        _reloj.Avanzar(TimeSpan.FromDays(1));
        await servicio.ProcesarAsync(CancellationToken.None);

        publicaciones.Should().Be(2);
        var eventos = await EventosAsync(arnes, _tenantZ.Id, RecalcularCumplimientoInbound.TipoEstable);
        eventos.Should().OnlyContain(e => e.AgregadoId == contrato);
        eventos.Select(e => e.ClaveIdempotencia).Should()
            .BeEquivalentTo([$"dia:exigencia-04:{Hoy.DayNumber}:{contrato:N}", $"dia:exigencia-04:{diaSiguiente.DayNumber}:{contrato:N}"]);
        (await ContarAsync(arnes, _tenantZ.Id, null)).Should().Be(0);
    }

    [Fact]
    public async Task Tras_el_fallo_del_segundo_lote_se_reintenta_solo_el_Tenant_propietario_afectado()
    {
        var lote = EmisorCaducidadesInbound.EventosPorGuardado;
        var guardadosDeX = 0;
        await using var arnes = await CrearArnesAsync(requisitosExtraDeX: lote - 1, configurar: s =>
        {
            s.AddScoped<ITenantsQueryContext>(sp => new CatalogoConPrimero(
                sp.GetRequiredService<CaeManagerDbContext>(), _tenantX.Id));
            s.AddScoped<IUnitOfWork>(sp => new UnidadConFallo(
                sp.GetRequiredService<CaeManagerDbContext>(),
                () => AmbitoTenantExplicito.TenantIdActual == _tenantX.Id && ++guardadosDeX == 2));
        });
        var servicio = Servicio(arnes);

        var primeraPasada = await servicio.ProcesarAsync(CancellationToken.None);

        guardadosDeX.Should().Be(2);
        primeraPasada.Should().NotContainKey(_tenantX.Id);
        primeraPasada.Should().ContainKey(_tenantY.Id).WhoseValue.Should().Be(new ResultadoEmisionCaducidades(false, 1, 1, 0));
        var primerLote = await EventosAsync(arnes, _tenantX.Id);
        primerLote.Should().HaveCount(lote);
        (await ContarAsync(arnes, _tenantY.Id, null)).Should().Be(2);

        _reloj.Avanzar(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        ComprobarSoloCadenasApagadas(await servicio.ProcesarAsync(CancellationToken.None));
        guardadosDeX.Should().Be(2, "todavía no se cumplieron los cinco minutos");
        _reloj.Avanzar(TimeSpan.FromSeconds(1));

        var reintento = await servicio.ProcesarAsync(CancellationToken.None);

        reintento.Keys.Should().BeEquivalentTo([_tenantX.Id, _tenantZ.Id, _tec.Id, TenantSeedData.IdPorDefecto]);
        var resultado = reintento[_tenantX.Id];
        (resultado.Caducados + resultado.PorVencer).Should().Be(1);
        resultado.YaEmitidos.Should().Be(lote);
        var eventos = await EventosAsync(arnes, _tenantX.Id);
        eventos.Select(e => e.Id).Should().Contain(primerLote.Select(e => e.Id));
        eventos.Select(e => (e.Tipo, e.ClaveIdempotencia)).Should().HaveCount(lote + 1).And.OnlyHaveUniqueItems();
        (await ContarAsync(arnes, _tenantY.Id, null)).Should().Be(2);
    }

    [Fact]
    public async Task Repetir_la_pasada_el_mismo_dia_y_los_dias_siguientes_no_duplica_ningun_hecho()
    {
        await using var arnes = await CrearArnesAsync();

        await Servicio(arnes).ProcesarAsync(CancellationToken.None);
        var tras1 = await ContarAsync(arnes, null, null);
        tras1.Should().Be(4);

        // Un servicio nuevo no recuerda su marca en memoria (otra ranura tras un relevo): la pasada se repite entera.
        await Servicio(arnes).ProcesarAsync(CancellationToken.None);
        (await ContarAsync(arnes, null, null)).Should().Be(tras1, "las claves ya registradas no se vuelven a registrar");

        // Al día siguiente el caducado no se repite, y el por vencer de 30 días tampoco (ahora vence dentro de 29: la misma ola).
        _reloj.Avanzar(TimeSpan.FromDays(1));
        await Servicio(arnes).ProcesarAsync(CancellationToken.None);
        (await ContarAsync(arnes, null, DocumentoCaducado.TipoEstable)).Should().Be(2);
        (await ContarAsync(arnes, null, DocumentoPorVencer.TipoEstable)).Should().Be(2);
    }

    [Fact]
    public async Task El_dia_de_negocio_es_el_de_Madrid_y_no_el_de_UTC()
    {
        // A las 23:30 UTC ya es el día siguiente en Madrid, también en horario de verano.
        await using var arnes = await CrearArnesAsync(conDocumentoQueVenceHoy: true);
        _reloj.Avanzar(TimeSpan.FromHours(13.5));
        DiaDeNegocio.Hoy(_reloj).Should().Be(Hoy.AddDays(1));

        await Servicio(arnes).ProcesarAsync(CancellationToken.None);

        foreach (var tenant in new[] { _tenantX, _tenantY })
            (await ContarAsync(arnes, tenant.Id, DocumentoCaducado.TipoEstable)).Should().Be(2, "el seguro y el documento que vencía en el día UTC");
    }

    [Fact]
    public async Task El_bucle_hospedado_espera_el_liderazgo_y_procesa_el_nuevo_dia_de_Madrid()
    {
        var consultasAlCatalogo = 0;
        await using var arnes = await CrearArnesAsync(conDocumentoQueVenceHoy: true, configurar: s =>
        {
            s.AddScoped<PublicadorCumplimientoInbound>();
            s.AddScoped<ITenantsQueryContext>(sp =>
            {
                consultasAlCatalogo++;
                return sp.GetRequiredService<CaeManagerDbContext>();
            });
        });
        var diaSiguiente = Hoy.AddDays(1);
        var antesDeMedianoche = new DateTimeOffset(DiaDeNegocio.InicioEnUtc(diaSiguiente).AddSeconds(-2));
        _reloj.Avanzar(antesDeMedianoche - _reloj.GetUtcNow());
        var configuracion = new ConfigurationBuilder().AddInMemoryCollection(
            [new("ConnectionStrings:CaeManagerDbRuntime", BaseDatosPostgresDePruebas.CadenaComoRuntime(arnes.CadenaPropietario))]).Build();
        var eleccion = new EleccionLiderPostgresService(configuracion, new EntornoDePrueba("Production"));
        using var servicio = new CaducidadesInboundHostedService(arnes.Servicios.GetRequiredService<IServiceScopeFactory>(),
            eleccion, _reloj, NullLogger<CaducidadesInboundHostedService>.Instance);
        var bloqueoTomado = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var liberar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var plazo = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var otraReplica = eleccion.IntentarEjecutarComoLiderAsync(CaducidadesInboundHostedService.ClaveDeLider, async ct =>
        {
            bloqueoTomado.TrySetResult();
            await liberar.Task.WaitAsync(ct);
        }, plazo.Token);

        try
        {
            await bloqueoTomado.Task.WaitAsync(plazo.Token);
            await servicio.StartAsync(plazo.Token);
            var (espera, vencer) = await _reloj.Esperas.Reader.ReadAsync(plazo.Token);
            espera.Should().Be(TimeSpan.FromSeconds(3), "el siguiente ciclo cae un segundo después de medianoche en Madrid");
            consultasAlCatalogo.Should().Be(0);
            (await ContarAsync(arnes, null, null)).Should().Be(0);
            (await ContarAsync(arnes, null, RecalcularCumplimientoInbound.TipoEstable)).Should().Be(0);

            liberar.TrySetResult();
            (await otraReplica).Should().BeTrue();
            _reloj.Avanzar(espera);
            vencer();
            await _reloj.Esperas.Reader.ReadAsync(plazo.Token);

            consultasAlCatalogo.Should().Be(1);
            foreach (var tenant in new[] { _tenantX, _tenantY })
                (await ContarAsync(arnes, tenant.Id, DocumentoCaducado.TipoEstable)).Should().Be(2);
            var eventos = await EventosAsync(arnes, _tenantX.Id, RecalcularCumplimientoInbound.TipoEstable);
            eventos.Should().ContainSingle().Which.ClaveIdempotencia.Should()
                .Be($"dia:exigencia-04:{diaSiguiente.DayNumber}:{_contratoPorTenant[_tenantX.Id]:N}");
            (await ContarAsync(arnes, _tenantZ.Id, null)).Should().Be(0);
        }
        finally
        {
            liberar.TrySetResult();
            await servicio.StopAsync(CancellationToken.None);
            await otraReplica;
        }
    }

    [Fact]
    public async Task Con_C1_apagada_se_reintenta_en_cada_ciclo_incluso_sin_linea()
    {
        var lecturas = 0;
        await using var arnes = await CrearArnesAsync(configurar: s =>
            s.AddScoped<ILineaInboundQueryContext>(sp =>
            {
                if (AmbitoTenantExplicito.TenantIdActual == _tec.Id)
                    lecturas++;
                return sp.GetRequiredService<CaeManagerDbContext>();
            }));
        var servicio = Servicio(arnes);

        (await servicio.ProcesarAsync(default))[_tec.Id].Should().Be(ResultadoEmisionCaducidades.Apagada);
        lecturas.Should().Be(1);
        _reloj.Avanzar(TimeSpan.FromMinutes(15));
        ComprobarSoloCadenasApagadas(await servicio.ProcesarAsync(default));
        lecturas.Should().Be(2);
    }

    [Fact]
    public async Task Contratar_Inbound_a_media_manana_reabre_caducidades_y_avisos_del_dia_en_el_Tenant_TCE_y_el_Tenant_TEC()
    {
        Guid[] sinLinea = [_tenantZ.Id, _tec.Id];
        var consultas = new List<Guid>();
        var avisos = new List<Guid>();
        await using var arnes = await CrearArnesAsync(configurar: s =>
        {
            s.AddScoped<ILineaInboundQueryContext>(sp =>
            {
                if (AmbitoTenantExplicito.TenantIdActual is { } id && sinLinea.Contains(id))
                    consultas.Add(id);
                return sp.GetRequiredService<CaeManagerDbContext>();
            });
            s.AddScoped<EjecutorAvisosInternosInbound>(sp =>
            {
                if (AmbitoTenantExplicito.TenantIdActual is { } id && sinLinea.Contains(id))
                    avisos.Add(id);
                return new(sp.GetRequiredService<IServiceScopeFactory>(), _reloj, new CanalSinEntregas());
            });
        });
        await using (var datos = DatosDePrueba(arnes, _tenantZ.Id))
        {
            (await datos.ProductosContratados.SingleAsync()).Finalizar(Ahora.UtcDateTime, Ahora.UtcDateTime);
            await datos.SaveChangesAsync();
        }
        using var servicio = new CaducidadesInboundHostedService(arnes.Servicios.GetRequiredService<IServiceScopeFactory>(),
            eleccionLider: null!, _reloj, NullLogger<CaducidadesInboundHostedService>.Instance,
            new ConfigurationManager { ["Inbound:AvisosInternos:Habilitados"] = "true" });
        var inicial = await servicio.ProcesarAsync(default);
        foreach (var id in sinLinea)
            inicial[id].Should().Be(ResultadoEmisionCaducidades.Apagada);
        consultas.Should().BeEquivalentTo(sinLinea);
        avisos.Should().BeEmpty();
        _reloj.Avanzar(TimeSpan.FromMinutes(30));
        var ahora = _reloj.GetUtcNow().UtcDateTime;
        foreach (var id in sinLinea)
        {
            await using var datos = DatosDePrueba(arnes, id);
            datos.ProductosContratados.Add(ProductoContratado.Contratar(LineaProductoContratado.Inbound, "cus_PagadorPrueba",
                TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, ahora, ahora));
            if (id == _tenantZ.Id)
                (await datos.ConfiguracionesInboundTenant.SingleAsync()).CambiarModo(
                    CadenaInbound.DocumentoCaducado, ModoCadena.Activa, _usuario, ahora);
            await datos.SaveChangesAsync();
        }

        // Con C-1 apagada no hubo pasada de Empresa. La activación se detecta antes de cumplirse una hora.
        _reloj.Avanzar(TimeSpan.FromMinutes(15));
        var pasada = await servicio.ProcesarAsync(default);
        pasada[_tenantZ.Id].Should().Be(new ResultadoEmisionCaducidades(false, 1, 1, 0));
        pasada[_tec.Id].CadenaApagada.Should().BeTrue();
        avisos.Should().BeEquivalentTo(sinLinea);
        _reloj.Avanzar(TimeSpan.FromMinutes(15));
        var siguiente = await servicio.ProcesarAsync(default);
        siguiente.Keys.Should().BeEquivalentTo([_tec.Id, TenantSeedData.IdPorDefecto]);
        siguiente.Values.Should().OnlyContain(r => r == ResultadoEmisionCaducidades.Apagada);
    }

    [Fact]
    public async Task Recontratar_Inbound_con_C1_activa_y_sin_avisos_internos_recupera_al_Trabajador_sin_duplicar_la_Empresa()
    {
        var empresa = new Empresa("Montajes", "B10380194");
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Pilar", "Gil", "12345678Z");
        await using var arnes = await CrearArnesAsync(trabajadorDeX: trabajador.Id);
        await AsignarAsync(arnes, trabajador, empresa);
        (await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(arnes.CadenaPropietario, _tec.Id)).Should().Be(1);
        await using var datos = DatosDePrueba(arnes, _tenantX.Id);
        // La confirmación usa el instante real de PostgreSQL, que puede ir por detrás del reloj de la prueba.
        var inicioDeHoy = DiaDeNegocio.InicioEnUtc(Hoy);
        (await datos.ProductosContratados.SingleAsync()).Finalizar(inicioDeHoy, inicioDeHoy);
        await datos.SaveChangesAsync();
        using var servicio = Servicio(arnes);

        (await servicio.ProcesarAsync(default))[_tenantX.Id].Should().Be(new ResultadoEmisionCaducidades(false, 1, 1, 0));
        _reloj.Avanzar(TimeSpan.FromMinutes(30));
        datos.ProductosContratados.Add(ProductoContratado.Contratar(LineaProductoContratado.Inbound, "cus_PagadorPrueba",
            TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, inicioDeHoy, _reloj.GetUtcNow().UtcDateTime));
        await datos.SaveChangesAsync();

        _reloj.Avanzar(TimeSpan.FromMinutes(29));
        (await servicio.ProcesarAsync(default)).Should().NotContainKey(_tenantX.Id);
        _reloj.Avanzar(TimeSpan.FromMinutes(1));
        (await servicio.ProcesarAsync(default))[_tenantX.Id].Should().Be(new ResultadoEmisionCaducidades(false, 1, 0, 2));
        (await servicio.ProcesarAsync(default)).Should().NotContainKey(_tenantX.Id);
        (await EventosAsync(arnes, _tenantX.Id)).Should().HaveCount(3)
            .And.ContainSingle(e => e.Payload.Contains(trabajador.Id.ToString()));
    }

    private sealed class CanalSinEntregas : ICanalAvisosInternosInbound
    {
        public Task<bool> EntregarAsync(Guid entregaId, Guid usuarioId, CanalAvisoInbound canal, string? correo,
            CancellationToken cancellationToken) => throw new InvalidOperationException("No hay destinatarios en esta prueba.");
    }

    [Fact]
    public async Task Un_fallo_del_recalculo_no_invalida_las_caducidades_y_solo_se_reintenta_el_recalculo()
    {
        var fallar = true;
        await using var arnes = await CrearArnesAsync(configurar: s => s.AddScoped<PublicadorCumplimientoInbound>(sp =>
            fallar ? throw new InvalidOperationException("Fallo de publicación simulado") :
                ActivatorUtilities.CreateInstance<PublicadorCumplimientoInbound>(sp)));
        var servicio = Servicio(arnes);

        var resultados = await servicio.ProcesarAsync(CancellationToken.None);
        resultados.Should().ContainKey(_tenantX.Id).WhoseValue.Caducados.Should().Be(1);
        (await ContarAsync(arnes, _tenantX.Id, RecalcularCumplimientoInbound.TipoEstable)).Should().Be(0);

        fallar = false;
        ComprobarSoloCadenasApagadas(await servicio.ProcesarAsync(CancellationToken.None));
        (await ContarAsync(arnes, _tenantX.Id, RecalcularCumplimientoInbound.TipoEstable)).Should().Be(1);
        (await ContarAsync(arnes, _tenantX.Id, DocumentoCaducado.TipoEstable)).Should().Be(1);
    }

    // ── Arnés ────────────────────────────────────────────────────────────────

    private void ComprobarSoloCadenasApagadas(IReadOnlyDictionary<Guid, ResultadoEmisionCaducidades> pasada)
    {
        pasada.Keys.Should().BeEquivalentTo([TenantSeedData.IdPorDefecto, _tenantZ.Id, _tec.Id]);
        pasada.Values.Should().OnlyContain(r => r == ResultadoEmisionCaducidades.Apagada);
    }

    private CaducidadesInboundHostedService Servicio(ArnesDeArranqueRuntime arnes) =>
        new(arnes.Servicios.GetRequiredService<IServiceScopeFactory>(), eleccionLider: null!, _reloj,
            NullLogger<CaducidadesInboundHostedService>.Instance);

    private static Task<DateOnly> HoyEnMadridAsync(CaeManagerDbContext datos) =>
        datos.Database.SqlQueryRaw<DateOnly>("""
            SELECT (statement_timestamp() AT TIME ZONE 'Europe/Madrid')::date AS "Value"
            """).SingleAsync();

    private async Task<ArnesDeArranqueRuntime> CrearArnesAsync(bool conDocumentoQueVenceHoy = false,
        Action<IServiceCollection>? configurar = null, int requisitosExtraDeX = 0, Guid? trabajadorDeX = null)
    {
        var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, serviciosAdicionales: s =>
        {
            // Composición a mano que copia los registros del servicio de InfrastructureServiceCollectionExtensions (sin el
            // HostedService) y los lectores que usa; no ejecuta aquel registro: si cambia, esto no se entera.
            s.AddSingleton<TimeProvider>(_reloj);
            s.AddScoped<IBandejaSalidaEventos, BandejaSalidaEventos>();
            s.AddScoped<IClavesDeBandejaSalida, ClavesDeBandejaSalida>();
            s.AddScoped<EmisorCaducidadesInbound>();
            s.AddScoped<ILineaInboundQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
            s.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<CaeManagerDbContext>());
            s.AddScoped<IConfiguracionInboundQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
            s.AddScoped<IContratosAccesoQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
            s.AddScoped<IEvidenciasInboundQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
            s.AddScoped<IPlantillasRequisitosQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
            s.AddScoped<ITiposDocumentoQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
            configurar?.Invoke(s);
        });

        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(arnes.CadenaPropietario).Options;
        await using (var propietario = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), new TenantActualAmbiental()))
        {
            Hoy = await HoyEnMadridAsync(propietario);
            _reloj.Ahora = Ahora;
            propietario.Tenants.AddRange(_tenantX, _tenantY, _tenantZ, _tec);
            await propietario.SaveChangesAsync();
            // Estas pruebas miden las caducidades de evidencias ya aceptadas y citan originales ficticios. Que una aceptación
            // exija un original legible lo prueba EvidenciasInboundBajoRuntimeTests; aquí, en la base propia de cada prueba,
            // se retira ese disparador con el rol propietario.
            await propietario.Database.ExecuteSqlRawAsync(
                """ALTER TABLE public."EvidenciasInbound" DISABLE TRIGGER enlazar_evidencia_anterior""");
        }

        foreach (var tenant in new[] { _tenantX, _tenantY, _tenantZ })
        {
            await using var datos = DatosDePrueba(arnes, tenant.Id);
            var ahora = DateTime.UtcNow;
            datos.ProductosContratados.Add(ProductoContratado.Contratar(LineaProductoContratado.Inbound, "cus_PagadorPrueba",
                TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, ahora.AddDays(-2), ahora));
            await datos.SaveChangesAsync();
        }
        await SembrarAsync(arnes, _tenantX.Id, ModoCadena.Activa, conDocumentoQueVenceHoy, requisitosExtraDeX, trabajadorDeX);
        await SembrarAsync(arnes, _tenantY.Id, ModoCadena.SoloProponer, conDocumentoQueVenceHoy);
        await SembrarAsync(arnes, _tenantZ.Id, ModoCadena.Apagada, conDocumentoQueVenceHoy);
        return arnes;
    }

    /// <summary>
    /// Un Tenant TCE con un Centro, un contrato de acceso vinculado y dos requisitos de la Empresa contratista: un seguro ya
    /// caducado y una póliza que vence dentro de 30 días. Se siembra como lo haría el Tenant, bajo su RLS.
    /// </summary>
    private async Task SembrarAsync(ArnesDeArranqueRuntime arnes, Guid tenantId, ModoCadena modo, bool conDocumentoQueVenceHoy,
        int requisitosExtra = 0, Guid? trabajador = null)
    {
        using var _ = AmbitoTenantExplicito.Establecer(tenantId);
        using var ambito = arnes.Servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();

        var cliente = Empresa.CrearComoCliente("Cliente empresarial de prueba", "B10380186", false, null, null);
        var contratista = new Empresa("Montajes Moncayo S.L.", "B10380194");
        contexto.Empresas.AddRange(cliente, contratista);
        var centro = new Centro(cliente.Id, cliente.Id, "Nave de prueba");
        contexto.Centros.Add(centro);
        // Sin datos personales, de forma explícita: el constructor de TipoDocumento supone por omisión CategoriaEspecialSalud
        // (falla cerrado), y un tipo que revela salud no emite ningún hecho (art. 9 RGPD, EmisorCaducidadesInbound).
        var seguro = TipoSinSalud("Seguro de responsabilidad civil", 0);
        var poliza = TipoSinSalud("Póliza de accidentes", 1);
        var adicionales = Enumerable.Range(0, requisitosExtra)
            .Select(i => TipoSinSalud($"Documento adicional {i + 1}", i + 3)).ToList();
        contexto.TiposDocumento.AddRange(seguro, poliza);
        contexto.TiposDocumento.AddRange(adicionales);
        await contexto.SaveChangesAsync();

        var atributos = new AtributosRequisito(
            OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null,
            DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec);
        var plantilla = PlantillaRequisitos.ParaCentro(centro.Id);
        plantilla.AnadirRequisito(seguro, null, atributos);
        plantilla.AnadirRequisito(poliza, null, atributos);
        foreach (var adicional in adicionales)
            plantilla.AnadirRequisito(adicional, null, atributos);
        TipoDocumento? licencia = null;
        if (conDocumentoQueVenceHoy)
        {
            licencia = TipoSinSalud("Licencia de actividad", 2);
            contexto.TiposDocumento.Add(licencia);
            await contexto.SaveChangesAsync();
            plantilla.AnadirRequisito(licencia, null, atributos);
        }

        TipoDocumento? formacion = null;
        if (trabajador is not null)
        {
            formacion = new TipoDocumento("Formación PRL", null, false, 3, AmbitoAplicacion.Trabajador,
                sensibilidad: SensibilidadDocumental.DatosPersonales);
            contexto.TiposDocumento.Add(formacion);
            await contexto.SaveChangesAsync();
            plantilla.AnadirRequisito(formacion, null, atributos);
        }
        contexto.PlantillasRequisitos.Add(plantilla);

        var inicio = Hoy.AddDays(-10);
        var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, inicio, null, null);
        contrato.VincularTenantContratista(_tec.Id);
        contexto.ContratosAcceso.Add(contrato);
        await contexto.SaveChangesAsync();

        void Dar(TipoDocumento tipo, DateOnly vence, Guid? trabajadorId = null) => contexto.EvidenciasInbound.Add(EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contrato.Id, _tec.Id, Guid.NewGuid(), Guid.NewGuid()),
            tipo.Id, trabajadorId is null ? new EvidenciaInbound.Sujeto(null, "Montajes Moncayo S.L.", null)
                : new EvidenciaInbound.Sujeto(trabajadorId, "Pilar", "12345678Z"), Hoy.AddMonths(-1), vence,
            soloConclusionAptitud: false, null, new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
            _usuario, Ahora.UtcDateTime));
        Dar(seguro, Hoy.AddDays(-3));
        Dar(poliza, Hoy.AddDays(30));
        foreach (var adicional in adicionales)
            Dar(adicional, Hoy.AddDays(-3));
        if (licencia is not null)
            Dar(licencia, Hoy);
        if (formacion is not null)
            Dar(formacion, Hoy.AddDays(-2), trabajador);

        // La fila de configuración solo existe con versión >= 1 (CK_ConfiguracionesInboundTenant_VersionPositiva): un cambio al
        // mismo modo que el de por omisión (Apagada) no sube la versión, y la fila de versión 0 no se puede guardar. Un Tenant con
        // la cadena apagada de forma explícita es, como en producción, uno que la encendió y la volvió a apagar (versión 2).
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        if (modo == ConfiguracionInboundTenant.ModoCadenaPorOmision)
            configuracion.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, _usuario, Ahora.UtcDateTime);
        configuracion.CambiarModo(CadenaInbound.DocumentoCaducado, modo, _usuario, Ahora.UtcDateTime);
        configuracion.NumeroVersion.Should().BeGreaterThanOrEqualTo(1, "la fila de versión 0 no se puede guardar");
        contexto.ConfiguracionesInboundTenant.Add(configuracion);
        await contexto.SaveChangesAsync();

        _contratoPorTenant[tenantId] = contrato.Id;
        if (trabajador is not null)
            _evidenciaX = await contexto.EvidenciasInbound.Where(e => e.TrabajadorOrigenId == trabajador).Select(e => e.Id).SingleAsync();
    }

    private static CaeManagerDbContext DatosDePrueba(ArnesDeArranqueRuntime arnes, Guid tenantId)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(arnes.CadenaPropietario)
            .AddInterceptors(new TenantSelladoInterceptor(tenant)).Options;
        return new(opciones, new EphemeralDataProtectionProvider(), tenant);
    }

    private async Task AsignarAsync(ArnesDeArranqueRuntime arnes, Trabajador trabajador, Empresa empresa)
    {
        await using var tce = DatosDePrueba(arnes, _tenantX.Id);
        var contrato = await tce.ContratosAcceso.SingleAsync();
        await using var tec = DatosDePrueba(arnes, _tec.Id);
        tec.Empresas.Add(empresa);
        await tec.SaveChangesAsync();
        tec.Trabajadores.Add(trabajador);
        await tec.SaveChangesAsync();
        tec.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
            _tenantX.Id, contrato.Id, contrato.CentroId, trabajador.Id, _usuario, DateTime.UtcNow));
        await tec.SaveChangesAsync();
    }

    private static TipoDocumento TipoSinSalud(string nombre, int orden)
    {
        var tipo = new TipoDocumento(nombre, null, false, orden, AmbitoAplicacion.Empresa,
            sensibilidad: SensibilidadDocumental.SinDatosPersonales);
        tipo.RevelaSalud.Should().BeFalse("con un tipo que revela salud el emisor no emite nada y el test no probaría la emisión");
        return tipo;
    }

    private static async Task<long> ContarAsync(ArnesDeArranqueRuntime arnes, Guid? tenantId, string? tipo)
    {
        await using var conexion = new NpgsqlConnection(arnes.CadenaPropietario);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(
            """
            SELECT count(*) FROM "EventosBandejaSalida"
            WHERE (@t::uuid IS NULL OR "TenantId" = @t) AND (CASE WHEN @tipo::text IS NULL THEN "Tipo" LIKE 'Inbound.Documento%' ELSE "Tipo" = @tipo END)
            """, conexion);
        orden.Parameters.AddWithValue("t", (object?)tenantId ?? DBNull.Value);
        orden.Parameters.AddWithValue("tipo", (object?)tipo ?? DBNull.Value);
        return (long)(await orden.ExecuteScalarAsync())!;
    }

    private static async Task<List<Guid>> AgregadosAsync(ArnesDeArranqueRuntime arnes, Guid tenantId)
    {
        await using var conexion = new NpgsqlConnection(arnes.CadenaPropietario);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(
            """SELECT "AgregadoId" FROM "EventosBandejaSalida" WHERE "TenantId" = @t AND "Tipo" LIKE 'Inbound.Documento%'""", conexion);
        orden.Parameters.AddWithValue("t", tenantId);
        var agregados = new List<Guid>();
        await using var lector = await orden.ExecuteReaderAsync();
        while (await lector.ReadAsync())
            agregados.Add(lector.GetGuid(0));
        return agregados;
    }

    private static async Task<List<EventoBandejaSalida>> EventosAsync(ArnesDeArranqueRuntime arnes, Guid tenantId, string? tipo = null)
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(arnes.CadenaPropietario).Options;
        await using var propietario = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), new TenantActualAmbiental());
        return await propietario.EventosBandejaSalida.IgnoreQueryFilters().AsNoTracking()
            .Where(e => e.TenantId == tenantId && (tipo == null ? e.Tipo.StartsWith("Inbound.Documento") : e.Tipo == tipo))
            .ToListAsync();
    }

    // Hace que la pasada del Tenant propietario sano deba continuar después del fallo del primero.
    private sealed class CatalogoConPrimero(ITenantsQueryContext contexto, Guid primero) : ITenantsQueryContext
    {
        public IQueryable<Tenant> Tenants => contexto.Tenants.OrderBy(t => t.Id == primero ? 0 : 1);
        public IQueryable<DelegacionTenant> DelegacionesTenant => contexto.DelegacionesTenant;
        public IQueryable<AsignacionOperadorDelegado> AsignacionesOperadorDelegado => contexto.AsignacionesOperadorDelegado;
        public IQueryable<RegistroActividadSoporte> RegistrosActividadSoporte => contexto.RegistrosActividadSoporte;
    }

    private sealed class UnidadConFallo(CaeManagerDbContext contexto, Func<bool> fallar) : IUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            fallar() ? throw new InvalidOperationException("Fallo simulado en el segundo lote") : contexto.SaveChangesAsync(cancellationToken);
    }

    private sealed class ClavesConObservador(ClavesDeBandejaSalida reales, Action<string> observar) : IClavesDeBandejaSalida
    {
        public Task<IReadOnlySet<string>> YaRegistradasAsync(
            string tipo, IReadOnlyCollection<string> claves, CancellationToken cancellationToken)
        {
            observar(tipo);
            return reales.YaRegistradasAsync(tipo, claves, cancellationToken);
        }
    }

    private sealed class RelojFijo : TimeProvider
    {
        public DateTimeOffset Ahora { get; set; }

        public Channel<(TimeSpan Espera, Action Vencer)> Esperas { get; } = Channel.CreateUnbounded<(TimeSpan, Action)>();

        public void Avanzar(TimeSpan intervalo) => Ahora += intervalo;

        public override DateTimeOffset GetUtcNow() => Ahora;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Esperas.Writer.TryWrite((dueTime, () => callback(state)));
            return new TemporizadorManual();
        }

        private sealed class TemporizadorManual : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
