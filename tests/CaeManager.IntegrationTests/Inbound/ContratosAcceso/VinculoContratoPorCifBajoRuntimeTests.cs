using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

/// <summary>
/// Vínculo del contrato de acceso con el Tenant TEC por el CIF de su Empresa contratista (DN-1 (b), decisión de Chris del
/// 2026-12-05): <c>app_inbound_vincular_contrato_por_cif(p_contrato, p_version)</c> bajo <c>cae_app_runtime</c> con el contexto
/// firmado. Resuelve el CIF de la Empresa contratista del propio contrato en <c>CifsPropietarioTenant</c> (sembrada aquí con la
/// identidad propietaria: su escritor de Plataforma va en otra PR), escribe el vínculo una sola vez, el disparador lo copia a
/// las participaciones, deja la traza del cotejo y cuenta para sus límites; nunca devuelve el Tenant TEC, y un contrato de otro
/// Tenant es «sin coincidencia».
/// </summary>
public class VinculoContratoPorCifBajoRuntimeTests : IAsyncLifetime
{
    private const string CifTec = "B10380194";
    private const string CifSinTenant = "B10380251";

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Logística Delta Sur S.A.");
    private readonly Tenant _otroTce = new("Otro Tenant TCE");
    private readonly Tenant _tec = new("Montajes Moncayo S.L.");
    private readonly Guid _gestora = Guid.NewGuid();
    private Guid _contrato;
    private Guid _contratoSinTenant;
    private Guid _contratoAjeno;

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_tce.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_tce, _otroTce, _tec);
            await contexto.SaveChangesAsync();
        }

        _contrato = await ContratoAsync(_tce.Id, "B10380186", CifTec, conLineaInbound: true);
        _contratoSinTenant = await ContratoAsync(_tce.Id, "B10380202", CifSinTenant, conLineaInbound: false);
        // Un contrato de otro Tenant TCE con la misma Empresa contratista: el Tenant del contexto no puede vincularlo.
        _contratoAjeno = await ContratoAsync(_otroTce.Id, "B10380186", CifTec, conLineaInbound: true);
        await using (var contexto = Contexto(_tec.Id))
        {
            contexto.Empresas.Add(new Empresa("Montajes Moncayo S.L.", CifTec));
            await contexto.SaveChangesAsync();
        }

        await EjecutarComoPropietarioAsync($"""
            INSERT INTO "CifsPropietarioTenant" ("TenantId", "Cif") VALUES ('{_tec.Id}', '{CifTec}');
            UPDATE "Tenants" SET "EsParticipanteTec" = true WHERE "Id" = '{_tec.Id}';
            """);
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Resuelve_el_CIF_escribe_el_vinculo_lo_copia_a_las_participaciones_y_deja_la_traza_sin_devolver_el_Tenant_TEC()
    {
        var version = await VersionAsync(_contrato);

        var (columnas, valor) = await VincularComoRuntimeAsync(_tce.Id, _contrato, version);

        columnas.Should().ContainSingle();
        valor.Should().Be("Vinculado").And.NotContain(_tec.Id.ToString());
        (await EscalarAsync($"""SELECT "TenantContratistaId"::text FROM "ContratosAcceso" WHERE "Id" = '{_contrato}'""")).Should().Be(_tec.Id.ToString());
        (await EscalarAsync($"""SELECT "Version"::text FROM "ContratosAcceso" WHERE "Id" = '{_contrato}'""")).Should().NotBe(version.ToString());
        (await EscalarAsync($"""
            SELECT count(*)::text FROM "ParticipacionesContratoAcceso"
             WHERE "ContratoAccesoId" = '{_contrato}' AND "TenantContratistaId" = '{_tec.Id}'
            """)).Should().Be("1", "TR_ContratosAcceso_CopiaTenantContratista copia el vínculo a la participación de la Empresa contratista");
        (await EscalarAsync($"""
            SELECT string_agg("Papel" || ':' || ("TenantId" = '{_tce.Id}')::text || ':' || "Encontrado"::text, ',' ORDER BY "Papel")
              FROM "ConsultasCifInbound" WHERE "TenantConsultanteId" = '{_tce.Id}' AND "Cif" = '{CifTec}'
            """)).Should().Be("Consultado:false:true,Consultante:true:true");

        var segunda = await VincularComoRuntimeAsync(_tce.Id, _contrato, await VersionAsync(_contrato));
        segunda.Valor.Should().Be("YaVinculado");
        (await ContarTrazaAsync(_tce.Id)).Should().Be(1, "un contrato ya vinculado no coteja ni cuenta");
    }

    [Fact]
    public async Task Un_contrato_de_otro_Tenant_es_sin_coincidencia_y_no_se_toca()
    {
        var (_, valor) = await VincularComoRuntimeAsync(_tce.Id, _contratoAjeno, await VersionAsync(_contratoAjeno));

        valor.Should().Be("SinCoincidencia");
        (await EscalarAsync($"""SELECT "TenantContratistaId"::text FROM "ContratosAcceso" WHERE "Id" = '{_contratoAjeno}'""")).Should().BeNull();
        (await ContarTrazaAsync(_tce.Id)).Should().Be(0);

        // Control positivo: el mismo contrato, desde su propio Tenant TCE (con la línea Inbound), sí se vincula.
        (await VincularComoRuntimeAsync(_otroTce.Id, _contratoAjeno, await VersionAsync(_contratoAjeno))).Valor.Should().Be("Vinculado");
    }

    [Fact]
    public async Task Sin_coincidencia_cuenta_y_deja_traza_y_otra_Version_no_escribe()
    {
        (await VincularComoRuntimeAsync(_tce.Id, _contratoSinTenant, await VersionAsync(_contratoSinTenant))).Valor.Should().Be("SinCoincidencia");
        (await ContarTrazaAsync(_tce.Id)).Should().Be(1, "un vínculo sin coincidencia también cuenta: es el que serviría para enumerar CIF");

        (await VincularComoRuntimeAsync(_tce.Id, _contrato, Guid.NewGuid())).Valor.Should().Be("ConflictoVersion");
        (await EscalarAsync($"""SELECT "TenantContratistaId"::text FROM "ContratosAcceso" WHERE "Id" = '{_contrato}'""")).Should().BeNull();
    }

    [Fact]
    public async Task Los_limites_del_cotejo_cuentan_tambien_para_el_vinculo()
    {
        await EjecutarComoPropietarioAsync($"""
            INSERT INTO public."ConsultasCifInbound"
                   ("Id", "TenantId", "TenantConsultanteId", "UsuarioConsultanteId", "Cif", "Papel", "Encontrado", "OcurridoEnUtc")
            SELECT gen_random_uuid(), '{_tce.Id}', '{_tce.Id}', '{_gestora}', '{CifSinTenant}', 'Consultante', false, now()
              FROM generate_series(1, {AnadeCotejoCifInbound.LimiteCotejosPorUsuarioHora});
            """);

        var version = await VersionAsync(_contrato);
        var llamada = () => VincularComoRuntimeAsync(_tce.Id, _contrato, version);

        (await llamada.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("54000");
        (await EscalarAsync($"""SELECT "TenantContratistaId"::text FROM "ContratosAcceso" WHERE "Id" = '{_contrato}'""")).Should().BeNull();
        (await ContarTrazaAsync(_tce.Id)).Should().Be(AnadeCotejoCifInbound.LimiteCotejosPorUsuarioHora, "un vínculo rechazado no deja fila");
    }

    private async Task<(List<string> Columnas, string? Valor)> VincularComoRuntimeAsync(Guid tenant, Guid contrato, Guid version)
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant, tenantOrigenId: tenant, usuarioId: _gestora,
            local: true, transaccion: transaccion);

        await using (var identidad = new NpgsqlCommand("SELECT session_user::text || '/' || current_user::text;", conexion, transaccion))
            ((string)(await identidad.ExecuteScalarAsync())!).Should().Be("cae_app_runtime/cae_app_runtime");

        var columnas = new List<string>();
        string? valor = null;
        await using (var comando = new NpgsqlCommand("SELECT * FROM public.app_inbound_vincular_contrato_por_cif(@contrato, @version);", conexion, transaccion))
        {
            comando.Parameters.AddWithValue("contrato", contrato);
            comando.Parameters.AddWithValue("version", version);
            await using var lector = await comando.ExecuteReaderAsync();
            for (var i = 0; i < lector.FieldCount; i++)
                columnas.Add(lector.GetName(i));
            while (await lector.ReadAsync())
                valor = lector.IsDBNull(0) ? null : lector.GetString(0);
        }

        await transaccion.CommitAsync();
        return (columnas, valor);
    }

    private async Task<Guid> ContratoAsync(Guid tenant, string cifCliente, string cifContratista, bool conLineaInbound)
    {
        await using var contexto = Contexto(tenant);
        if (conLineaInbound)
            contexto.ProductosContratados.Add(ProductoContratado.Contratar(LineaProductoContratado.Inbound, "cus_PagadorDeltaSur",
                TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow));
        var cliente = Empresa.CrearComoCliente("Cliente empresarial titular", cifCliente, false, null, null);
        var contratista = Empresa.CrearComoContraparte("Empresa contratista", cifContratista);
        contexto.Empresas.AddRange(cliente, contratista);
        var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo del titular");
        contexto.Centros.Add(centro);
        await contexto.SaveChangesAsync();
        var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, DiaDeNegocio.Hoy().AddDays(-10), null, null);
        contexto.ContratosAcceso.Add(contrato);
        await contexto.SaveChangesAsync();
        return contrato.Id;
    }

    private async Task<Guid> VersionAsync(Guid contrato) =>
        Guid.Parse((await EscalarAsync($"""SELECT "Version"::text FROM "ContratosAcceso" WHERE "Id" = '{contrato}'"""))!);

    private async Task<long> ContarTrazaAsync(Guid tenantConsultante) =>
        long.Parse((await EscalarAsync($"""
            SELECT count(*)::text FROM "ConsultasCifInbound" WHERE "TenantId" = '{tenantConsultante}' AND "Papel" = 'Consultante'
            """))!);

    private async Task<string?> EscalarAsync(string sql)
    {
        // Identidad propietaria: ve las filas de todos los Tenants sin la RLS.
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(sql, conexion);
        return await comando.ExecuteScalarAsync() as string;
    }

    private async Task EjecutarComoPropietarioAsync(string sql)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(sql, conexion);
        await comando.ExecuteNonQueryAsync();
    }

    private CaeManagerDbContext Contexto(Guid tenantId)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadena, n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenant))
            .Options;
        return new(opciones, new EphemeralDataProtectionProvider(), tenant);
    }
}
