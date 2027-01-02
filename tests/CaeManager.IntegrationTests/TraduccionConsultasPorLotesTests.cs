using System.Data;
using System.Data.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Documentos.PaqueteDocumental;
using CaeManager.Application.EstadoMaterializado;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.PendientesValidacion;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace CaeManager.IntegrationTests;

/// <summary>Traducción de las consultas de producción con el modelo real. El interceptor impide abrir la conexión.</summary>
public class TraduccionConsultasPorLotesTests
{
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Captura _captura = new();

    private CaeManagerDbContext CrearContexto()
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql("Host=localhost;Database=solo_modelo;Username=prueba")
            .AddInterceptors(_captura).Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(),
            new TenantActualAmbiental { TenantId = _tenant });
    }

    [Fact]
    public async Task Las_firmas_se_reducen_a_documentos_distintos_antes_de_unir_las_verificaciones()
    {
        await using var db = CrearContexto();
        var exigidas = new Dictionary<Guid, string?> { [Guid.NewGuid()] = null, [Guid.NewGuid()] = null };
        await FirmaParaSalida.ComprobarAsync(db, _tenant, exigidas, [], null, default);

        // Al montar el diccionario se sobrescribirían las filas repetidas. Comprobar la consulta antes de ese paso.
        var sql = _captura.Sentencias.Single(s => s.Contains("HuellaOriginalSha256", StringComparison.Ordinal));
        sql.Should().Contain("SELECT DISTINCT").And.Contain("CubreDocumentoCompleto").And.Contain("TenantId");
    }

    [Fact]
    public async Task Las_versiones_sin_campos_se_conservan_y_las_fuentes_se_agrupan_en_SQL()
    {
        await using var db = CrearContexto();
        _captura.TenantDelGenerado = _tenant;
        await DocumentosHechosParaOtroCliente.TodosLosAjenosAsync(db, db, db, db, _tenant, [], default);

        var sql = _captura.Sentencias.Single(s => s.Contains("FuenteDato", StringComparison.Ordinal));
        sql.Should().Contain("LEFT JOIN").And.Contain("GROUP BY").And.Contain("TenantId");
    }

    [Fact]
    public void La_exclusion_de_pendientes_se_compone_con_el_filtro_del_contrato_y_admite_empresa_sin_trabajador()
    {
        using var db = CrearContexto();
        var contrato = Guid.NewGuid();
        var sql = PendientesSinVeredicto.AlCorte(db.PendientesValidacionInbound, db.ContratosAcceso,
                db.EvidenciasInbound, db.VeredictosInbound, DateTime.UtcNow)
            .Where(p => p.ContratoAccesoId == contrato).Select(p => p.Id).ToQueryString();

        sql.Should().Contain("LEFT JOIN").And.Contain("TenantId").And.Contain("MaterializadoEnUtc")
            .And.Contain("SubidoEnUtc").And.Contain("IndexadoEnUtc")
            .And.MatchRegex("\"TrabajadorOrigenId\" IS (NULL|NOT DISTINCT FROM)");
    }

    [Fact]
    public async Task Se_traducen_las_dos_selecciones_de_contratos_y_la_lectura_N1()
    {
        await using var db = CrearContexto();
        var hoy = new DateOnly(2026, 12, 1);
        var actividad = PlantillaRequisitos.ParaActividad(new ActividadCatalogo("soldadura", "Soldadura"));
        var riesgo = PlantillaRequisitos.ParaRiesgo(RiesgoCatalogo.Nuevo("altura", "Altura"));
        foreach (var plantilla in new[] { actividad, riesgo })
        {
            var sql = ContratosDePlantilla.Abiertos(db, plantilla, hoy).AsNoTracking()
                .Include(c => c.Participaciones).OrderBy(c => c.Id).ToQueryString();
            sql.Should().Contain("SELECT DISTINCT").And.Contain("TenantId").And.Contain("EstaEliminado");
        }

        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), hoy, null, null);
        var propuesta = new AtributosInclusionRequisito(ModoVigenciaRequisito.LaPoneElDocumento, null, null,
            true, TiposContratacion.Todos, false, null, AmbitoDocumentoRequisito.GeneralTec);
        await RequisitosN1DelContrato.RebajaAlIncluirAsync(db, db, contrato, Guid.NewGuid(), propuesta, default);
        _captura.Sentencias.Last().Should().Contain("NivelOrigen").And.Contain("TenantId").And.Contain("Activa");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_hilo_propio_solo_se_admite_al_responder(bool respuesta)
    {
        await using var db = CrearContexto();
        var cartera = new AlcanceDatosServiceFalso(clienteIds: [Guid.NewGuid()]);
        await db.OrigenDelEnvioAsync(cartera, null, respuesta ? Guid.NewGuid() : null, Guid.NewGuid(), "Texto", default);

        _captura.Sentencias.Should().HaveCount(2);
        foreach (var sql in _captura.Sentencias)
            sql.Should().Contain(respuesta ? "LEFT JOIN" : "INNER JOIN").And.Contain("ConexionIntegracionId").And.Contain("TenantId");
    }

    [Fact]
    public async Task La_cobertura_y_los_pares_con_trabajador_visible_se_traducen_en_una_sentencia()
    {
        await using var db = CrearContexto();
        // Sin pares, el lector vuelve al cálculo sin pedir acreditaciones ni agregados del Centro de Trabajo.
        var lector = new LectorCumplimientoDeDireccion(db, null!, new AlcanceDatosServiceFalso(), db, db, null!);
        await lector.CumplimientoExigidoAsync(new HashSet<Guid> { Guid.NewGuid() }, default);
        _captura.Sentencias.Should().ContainSingle().Which.Should().Contain("GROUP BY").And.Contain("Trabajadores")
            .And.Contain("EstaEliminado").And.Contain("TenantId");
    }

    private sealed class Captura : DbCommandInterceptor, IDbConnectionInterceptor
    {
        public Guid? TenantDelGenerado { get; set; }
        public List<string> Sentencias { get; } = [];

        public InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result) =>
            throw new InvalidOperationException("La prueba de traducción no abre conexiones.");

        public ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) => new(InterceptionResult.Suppress());

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Sentencias.Add(command.CommandText);
            var filas = new DataTable();
            if (Sentencias.Count == 1 && TenantDelGenerado is { } tenant)
            {
                // Proyección de GeneradosParaOtroAsync. Una fila fuerza la lectura posterior de las versiones.
                foreach (var nombre in new[] { "TenantId", "DocumentoId", "CentroId", "TrabajadorId", "EmpresaId", "PlantillaDocumentoVersionId" })
                    filas.Columns.Add(nombre, typeof(Guid));
                filas.Rows.Add(tenant, Guid.NewGuid(), DBNull.Value, DBNull.Value, DBNull.Value, Guid.NewGuid());
            }
            return new(InterceptionResult<DbDataReader>.SuppressWithResult(filas.CreateDataReader()));
        }
    }
}
