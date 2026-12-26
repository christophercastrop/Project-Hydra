using System.Data;
using CaeManager.Application.Common;
using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// <c>app_inbound_documentos_para_indice</c> bajo <c>cae_app_runtime</c>: qué entrega a Sistema en el ámbito del Tenant TCE, a
/// quién se lo niega y qué traza deja en el Tenant TEC.
/// </summary>
public partial class SubidaDocumentalTecBajoRuntimeTests
{
    [Fact]
    public async Task Sistema_del_Tenant_TCE_lee_solo_los_metadatos_del_indice_y_deja_una_traza_sin_usuario()
    {
        var evento = await SubirConSenalAsync(perder: false);
        var contrato = await ContratoDeTceAsync();
        await using var tec = Runtime(Tec);
        var original = await tec.Documentos.AsNoTracking().SingleAsync();

        var filas = await LeerComoSistemaAsync(Tce, contrato);

        var fila = filas.Should().ContainSingle().Subject;
        (fila.DocumentoId, fila.TrabajadorId, fila.TipoDocumentoNombre, fila.SubidoUtc).Should().Be(
            ((Guid?)evento.AgregadoId, original.TrabajadorId, "Formación PRL", (DateTime?)original.CreadoEnUtc));
        var traza = await tec.AccesosLecturaInbound.AsNoTracking().SingleAsync();
        (traza.TenantId, traza.TenantLectorId, traza.ContratoAccesoId, traza.Tipo).Should().Be(
            (Tec.Id, Tce.Id, contrato, TipoAccesoLecturaInbound.IndicePendientes));
        (traza.UsuarioId, traza.TenantOrigenLectorId, traza.DocumentoId, traza.AutorizacionId).Should().Be(
            ((Guid?)null, (Guid?)null, (Guid?)null, (Guid?)null));
        traza.ConsentimientoId.Should().Be((await tec.ConsentimientosLecturaDocumental.SingleAsync()).Id);
        await using var tce = Runtime(Tce);
        (await tce.AccesosLecturaInbound.IgnoreQueryFilters().AnyAsync()).Should().BeFalse("la traza es del Tenant propietario del dato");
    }

    [Fact]
    public async Task Las_columnas_que_entrega_la_lectura_del_indice_son_una_lista_cerrada()
    {
        await using var tce = Runtime(Tce);
        (await tce.Database.SqlQuery<string>($"""
            SELECT pg_get_function_result('public.app_inbound_documentos_para_indice(uuid)'::regprocedure) AS "Value"
            """).SingleAsync()).Should().Be(
            """TABLE("DocumentoId" uuid, "TrabajadorId" uuid, "TipoDocumentoNombre" text, "SubidoUtc" timestamp with time zone)""");
    }

    [Fact]
    public async Task Una_sesion_con_usuario_sin_ambito_o_sin_firma_no_lee_para_el_indice()
    {
        await SubirConSenalAsync(perder: false);
        var contrato = await ContratoDeTceAsync();

        await using (var persona = Runtime(Tce))
            await DenegarIndiceAsync(() => LeerParaIndiceAsync(persona, contrato), "42501");
        // La misma persona, aunque su operación abra un ámbito explícito, sigue siendo una persona.
        using (AmbitoTenantExplicito.Establecer(Tce.Id))
        {
            await using var conAmbito = Aplicacion(Tce);
            await using var ambito = conAmbito.CreateAsyncScope();
            var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            await DenegarIndiceAsync(() => LeerParaIndiceAsync(db, contrato), "42501");
        }
        await using (var sistema = Sistema(Tce))
        {
            await using var ambito = sistema.CreateAsyncScope();
            var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            await DenegarIndiceAsync(() => LeerParaIndiceAsync(db, contrato), "42501");
        }
        await using (var sinFirma = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(Cadena)))
        {
            await sinFirma.OpenAsync();
            await using var orden = new NpgsqlCommand($"""
                SELECT set_config('app.tenant_id', '{Tce.Id}', false);
                SELECT * FROM public.app_inbound_documentos_para_indice('{contrato}')
                """, sinFirma);
            await DenegarIndiceAsync(() => orden.ExecuteNonQueryAsync(), "42501");
        }

        await using var tec = Runtime(Tec);
        (await tec.AccesosLecturaInbound.AnyAsync()).Should().BeFalse();
        (await LeerComoSistemaAsync(Tce, contrato)).Should().ContainSingle("control: el mismo contrato sí se lee como Sistema");
    }

    [Fact]
    public async Task El_contrato_de_otro_Tenant_no_entrega_nada_ni_deja_traza()
    {
        await SubirConSenalAsync(perder: false);
        var contrato = await ContratoDeTceAsync();

        (await LeerComoSistemaAsync(OtroTce, contrato)).Should().BeEmpty();
        (await LeerComoSistemaAsync(Tec, contrato)).Should().BeEmpty("el Tenant TEC del contrato tampoco es su Tenant lector");
        (await LeerComoSistemaAsync(Tce, Guid.NewGuid())).Should().BeEmpty();

        await using var tec = Runtime(Tec);
        (await tec.AccesosLecturaInbound.AnyAsync()).Should().BeFalse();
        (await LeerComoSistemaAsync(Tce, contrato)).Should().ContainSingle("control");
    }

    [Fact]
    public async Task Sin_lectura_vigente_no_hay_filas_y_con_lectura_sin_Documentos_hay_una_vacia()
    {
        await PrepararAsync(Tce, Tec, "Norte", "Ana");
        var contrato = await ContratoDeTceAsync();
        await using var tec = Runtime(Tec);

        (await LeerComoSistemaAsync(Tce, contrato)).Should().ContainSingle().Which.DocumentoId.Should().BeNull();
        (await tec.AccesosLecturaInbound.CountAsync()).Should().Be(1, "la lectura concedida se registra también vacía");

        tec.RevocacionesLecturaTenantTce.Add(RevocacionLecturaTenantTce.Revocar(Tce.Id, Tec.Usuario, DateTime.UtcNow));
        await tec.SaveChangesAsync();
        (await LeerComoSistemaAsync(Tce, contrato)).Should().BeEmpty();
        (await tec.AccesosLecturaInbound.CountAsync()).Should().Be(1, "sin lectura no hay traza");
    }

    [Fact]
    public async Task El_certificado_de_aptitud_no_entra_en_la_lectura_del_indice()
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana", salud: true);
        await using (var proveedor = Aplicacion(Tec))
        {
            using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
            await using var ambito = proveedor.CreateAsyncScope();
            (await SubirAsync(ambito.ServiceProvider, fila.Id)).Resultado.Should().Be(ResultadoSubidaTec.Subido);
        }

        (await LeerComoSistemaAsync(Tce, fila.ContratoAccesoId)).Should().ContainSingle().Which.DocumentoId.Should().BeNull();

        await using var persona = Runtime(Tce);
        (await persona.Database.SqlQuery<Guid>($"""
            SELECT "DocumentoId" AS "Value" FROM public.app_inbound_documentos_autorizados_v2({fila.ContratoAccesoId})
            """).ToListAsync()).Should().ContainSingle("control: quien valida sí lo lee por su vía");
    }

    [Theory]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task La_lectura_del_indice_exige_READ_COMMITTED(IsolationLevel aislamiento)
    {
        await PrepararAsync(Tce, Tec, "Norte", "Ana");
        var contrato = await ContratoDeTceAsync();
        using var tenant = AmbitoTenantExplicito.Establecer(Tce.Id);
        await using var sistema = Sistema(Tce);
        await using var ambito = sistema.CreateAsyncScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        await using var transaccion = await db.Database.BeginTransactionAsync(aislamiento);
        await DenegarIndiceAsync(() => LeerParaIndiceAsync(db, contrato), "25000");
    }

    [Theory]
    [InlineData("cae_app_runtime", true)]
    [InlineData("cae_app_soporte", false)]
    [InlineData("cae_app_aprovisionamiento", false)]
    [InlineData("public", false)]
    public async Task Solo_el_rol_de_los_procesos_ejecuta_la_lectura_del_indice(string rol, bool puede)
    {
        await using var conexion = new NpgsqlConnection(Cadena);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(
            "SELECT has_function_privilege(@rol, 'public.app_inbound_documentos_para_indice(uuid)', 'EXECUTE')", conexion);
        orden.Parameters.AddWithValue("rol", rol);
        (await orden.ExecuteScalarAsync()).Should().Be(puede);
    }

    [Fact]
    public async Task La_base_no_admite_una_persona_como_Sistema_ni_una_lectura_humana_sin_usuario()
    {
        await PrepararAsync(Tce, Tec, "Norte", "Ana");
        var contrato = await ContratoDeTceAsync();
        (await LeerComoSistemaAsync(Tce, contrato)).Should().ContainSingle();

        await using var conexion = new NpgsqlConnection(Cadena);
        await conexion.OpenAsync();
        foreach (var cambio in new[] { "\"UsuarioId\" = gen_random_uuid()", "\"Tipo\" = 'Listado'" })
        {
            await using var orden = new NpgsqlCommand($"""UPDATE public."AccesosLecturaInbound" SET {cambio}""", conexion);
            Func<Task> alterar = () => orden.ExecuteNonQueryAsync();
            var fallo = (await alterar.Should().ThrowAsync<PostgresException>()).Which;
            (fallo.SqlState, fallo.ConstraintName).Should().Be(("23514", "CK_AccesosLecturaInbound_UsuarioSegunTipo"));
        }

        await using var persona = Runtime(Tec);
        Func<Task> fabricar = () => persona.Database.ExecuteSqlAsync($"""
            INSERT INTO public."AccesosLecturaInbound" SELECT * FROM public."AccesosLecturaInbound"
            """);
        (await fabricar.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42501", "el runtime no escribe trazas");
    }

    private async Task<Guid> ContratoDeTceAsync()
    {
        await using var tce = Runtime(Tce);
        return await tce.ContratosAcceso.Select(c => c.Id).SingleAsync();
    }

    private async Task<List<FilaParaIndice>> LeerComoSistemaAsync(Sesion lector, Guid contrato)
    {
        using var tenant = AmbitoTenantExplicito.Establecer(lector.Id);
        await using var sistema = Sistema(lector);
        await using var ambito = sistema.CreateAsyncScope();
        return await LeerParaIndiceAsync(ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>(), contrato);
    }

    private static Task<List<FilaParaIndice>> LeerParaIndiceAsync(CaeManagerDbContext contexto, Guid contrato) =>
        contexto.Database.SqlQuery<FilaParaIndice>($"SELECT * FROM public.app_inbound_documentos_para_indice({contrato})").ToListAsync();

    private static async Task DenegarIndiceAsync(Func<Task> lectura, string estadoSql) =>
        (await lectura.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(estadoSql);

    private sealed class FilaParaIndice
    {
        public Guid? DocumentoId { get; init; }
        public Guid? TrabajadorId { get; init; }
        public string? TipoDocumentoNombre { get; init; }
        public DateTime? SubidoUtc { get; init; }
    }
}
