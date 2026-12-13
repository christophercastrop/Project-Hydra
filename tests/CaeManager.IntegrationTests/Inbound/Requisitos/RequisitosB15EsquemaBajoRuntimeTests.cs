using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Requisitos;

/// <summary>
/// Esquema de B-15 (migración <c>AnadeEsquemaRequisitosB15</c>) bajo <c>cae_app_runtime</c> con contexto firmado. X e Y son
/// dos Tenants TCE. Prueba que <c>ActividadesContrato</c>, <c>RiesgosContrato</c> y <c>AjustesRequisitoContrato</c> tienen RLS
/// forzada, sin DELETE y con UPDATE solo de lo editable; que Y ve cero filas de X; que las FK compuestas rechazan un contrato,
/// un requisito o un tipo de documento de otro Tenant; que los CHECK rechazan lo que el dominio no deja hacer; que solo un
/// ajuste por clave está vigente cada día; que el bloqueo de pago, el ámbito del documento y el criterio solo los lleva una
/// inclusión, y el runtime los edita (migración <c>AnadeAtributosPlantillaAInclusionB15b</c>); que el nivel del requisito se propaga al ajuste; y que el país de la Empresa
/// contratista solo admite dos letras en mayúsculas. Lo que cambió B15b-5 (retirar con fecha: anulación, periodo y cierre de
/// una Actividad, disparadores) lo prueba <c>RetirarConFechaEsquemaBajoRuntimeTests</c>.
/// </summary>
public class RequisitosB15EsquemaBajoRuntimeTests : IAsyncLifetime
{
    private static readonly DateOnly Hoy = CaeManager.Domain.Common.DiaDeNegocio.Hoy();

    private static readonly AtributosRequisito Basicos = new(
        OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, VigenciaMeses: null, ToleranciaDias: null,
        BloqueaAcceso: true, Criterio: null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
        AmbitoDocumentoRequisito.GeneralTec);

    private static readonly AtributosInclusionRequisito Inclusion = new(
        ModoVigenciaRequisito.Fija, VigenciaMeses: 12, ToleranciaDias: null, BloqueaAcceso: true, TiposContratacion.Todos,
        BloqueaPago: true, Criterio: "Firmado por el Trabajador", AmbitoDocumentoRequisito.EspecificoTce);

    private static readonly ValoresModificadosRequisito SinBloqueo = new(null, null, null, BloqueaAcceso: false);

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tceX = new("Tenant TCE X");
    private readonly Tenant _tceY = new("Tenant TCE Y");
    private readonly Guid _usuarioX = Guid.NewGuid();
    private readonly Guid _usuarioY = Guid.NewGuid();

    private ActividadCatalogo _actividad = null!;
    private RiesgoCatalogo _riesgo = null!;
    private Guid _contratoX;
    private Guid _contratoY;
    private RequisitoPlantilla _requisitoX = null!;
    private RequisitoPlantilla _requisitoQueSube = null!;
    private TipoDocumento _tipoX = null!;
    private TipoDocumento _tipoY = null!;
    private TipoDocumento _tipoDelQueSube = null!;
    private Guid _actividadContrato;
    private Guid _riesgoContrato;
    private Guid _modificacion;
    private Guid _inclusion;
    private Guid _ajusteDelQueSube;

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_tceX.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_tceX, _tceY);
            var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
            Cuenta(contexto, _usuarioX, _tceX.Id, roles[Roles.GestorCae]);
            Cuenta(contexto, _usuarioY, _tceY.Id, roles[Roles.GestorCae]);
            _actividad = new ActividadCatalogo("b15-soldadura", "Soldadura");
            _riesgo = RiesgoCatalogo.Nuevo("b15-caida-altura", "Caída en altura");
            contexto.CatalogoActividades.Add(_actividad);
            contexto.CatalogoRiesgos.Add(_riesgo);
            await contexto.SaveChangesAsync();
        }

        (_contratoX, _tipoX, _requisitoX, _requisitoQueSube, _tipoDelQueSube) = await SembrarTceAsync(_tceX.Id, "X");
        var tipoDelQueSube = _tipoDelQueSube;
        (_contratoY, _tipoY, _, _, _) = await SembrarTceAsync(_tceY.Id, "Y");

        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            var actividad = ActividadContrato.Anadir(_contratoX, _actividad, _usuarioX);
            var riesgo = RiesgoContrato.Proponer(_contratoX, _riesgo, _usuarioX);
            var modificacion = AjusteRequisitoContrato.Modificar(
                _contratoX, _requisitoX, _tipoX, SinBloqueo, "Visita puntual", _usuarioX, Hoy, null, Hoy);
            var inclusion = AjusteRequisitoContrato.Incluir(_contratoX, _tipoX, Inclusion, "Exigencia del contrato", _usuarioX, Hoy, null, Hoy);
            var delQueSube = AjusteRequisitoContrato.Modificar(
                _contratoX, _requisitoQueSube, tipoDelQueSube, SinBloqueo, "Nivel que cambia", _usuarioX, Hoy, null, Hoy);
            contexto.ActividadesContrato.Add(actividad);
            contexto.RiesgosContrato.Add(riesgo);
            contexto.AjustesRequisitoContrato.AddRange(modificacion, inclusion, delQueSube);
            await contexto.SaveChangesAsync();
            (_actividadContrato, _riesgoContrato, _modificacion, _inclusion, _ajusteDelQueSube) =
                (actividad.Id, riesgo.Id, modificacion.Id, inclusion.Id, delQueSube.Id);
        }
    }

    private async Task<(Guid Contrato, TipoDocumento Tipo, RequisitoPlantilla Requisito, RequisitoPlantilla QueSube, TipoDocumento TipoDelQueSube)> SembrarTceAsync(
        Guid tenantId, string sufijo)
    {
        await using var contexto = Contexto(tenantId);
        var cliente = Empresa.CrearComoCliente($"Cliente empresarial {sufijo}", "B10380186", false, null, null);
        var contratista = new Empresa($"Empresa contratista {sufijo}", "B10380194");
        contexto.Empresas.AddRange(cliente, contratista);
        var centro = new Centro(cliente.Id, cliente.Id, $"Centro {sufijo}");
        contexto.Centros.Add(centro);
        var tipo = new TipoDocumento($"Formación {sufijo}", null, false, 0, AmbitoAplicacion.Trabajador);
        var otroTipo = new TipoDocumento($"Carné {sufijo}", null, false, 1, AmbitoAplicacion.Trabajador);
        contexto.TiposDocumento.AddRange(tipo, otroTipo);
        await contexto.SaveChangesAsync();

        var baseN2 = new RequisitoBase($"b15-n2-{sufijo}".ToLowerInvariant(), "Base N2", "Convenio", NivelExigencia.N2);
        contexto.CatalogoRequisitosBase.Add(baseN2);
        var plantilla = PlantillaRequisitos.ParaCentro(centro.Id);
        var requisito = plantilla.AnadirRequisito(tipo, null, Basicos);
        var queSube = plantilla.AnadirRequisito(otroTipo, baseN2, Basicos with { Origen = OrigenRequisito.Convenio });
        contexto.PlantillasRequisitos.Add(plantilla);
        var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, Hoy.AddDays(-10), null, null);
        contexto.ContratosAcceso.Add(contrato);
        await contexto.SaveChangesAsync();
        return (contrato.Id, tipo, requisito, queSube, otroTipo);
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Theory]
    [InlineData("ActividadesContrato")]
    [InlineData("RiesgosContrato")]
    [InlineData("AjustesRequisitoContrato")]
    public async Task Las_tablas_nuevas_tienen_RLS_forzada_con_la_politica_de_aislamiento(string tabla)
    {
        await using var propietario = await PropietarioAsync();
        await using var orden = new NpgsqlCommand(
            $"""
            SELECT c.relrowsecurity, c.relforcerowsecurity,
                   (SELECT array_agg(p.polname::text ORDER BY p.polname) FROM pg_policy p WHERE p.polrelid = c.oid)
            FROM pg_class c WHERE c.oid = 'public."{tabla}"'::regclass;
            """, propietario);
        await using var lector = await orden.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();

        lector.GetBoolean(0).Should().BeTrue("ENABLE ROW LEVEL SECURITY");
        lector.GetBoolean(1).Should().BeTrue("FORCE ROW LEVEL SECURITY");
        lector.GetFieldValue<string[]>(2).Should().Equal("aislamiento_tenant");
    }

    [Theory]
    [InlineData("ActividadesContrato", "CerradaEnUtc", "ActividadId")]
    [InlineData("RiesgosContrato", "Validado", "RiesgoId")]
    [InlineData("RiesgosContrato", "Descartado", "DescripcionOtro")]
    [InlineData("AjustesRequisitoContrato", "VigenteHasta", "RequisitoId")]
    [InlineData("AjustesRequisitoContrato", "ToleranciaDias", "Clase")]
    [InlineData("AjustesRequisitoContrato", "BloqueaPago", "TipoDocumentoId")]
    [InlineData("AjustesRequisitoContrato", "AmbitoDocumento", "Entidad")]
    [InlineData("AjustesRequisitoContrato", "Criterio", "NivelOrigenRequisito")]
    public async Task El_runtime_lee_inserta_y_edita_solo_lo_editable_sin_borrar_y_Soporte_no_toca(
        string tabla, string editable, string fija)
    {
        // Las columnas de retirar con fecha (B15b-5) las detalla RetirarConFechaEsquemaBajoRuntimeTests.
        await using var propietario = await PropietarioAsync();

        async Task<bool> Privilegio(string sql, string rol, string objeto)
        {
            await using var orden = new NpgsqlCommand(sql, propietario);
            orden.Parameters.AddWithValue("rol", rol);
            orden.Parameters.AddWithValue("objeto", objeto);
            return (bool)(await orden.ExecuteScalarAsync())!;
        }

        Task<bool> Tabla(string rol, string privilegio) =>
            Privilegio($"SELECT has_table_privilege(@rol, 'public.\"{tabla}\"', @objeto)", rol, privilegio);
        Task<bool> Columna(string rol, string columna) =>
            Privilegio($"SELECT has_column_privilege(@rol, 'public.\"{tabla}\"', @objeto, 'UPDATE')", rol, columna);

        (await Tabla("cae_app_runtime", "SELECT")).Should().BeTrue();
        (await Tabla("cae_app_runtime", "INSERT")).Should().BeTrue();
        (await Tabla("cae_app_runtime", "DELETE")).Should().BeFalse("no se borra: se retira con fecha (D-23, B15b-5)");
        (await Columna("cae_app_runtime", editable)).Should().BeTrue(editable);
        foreach (var columna in new[] { "Id", "TenantId", "ContratoAccesoId", fija })
            (await Columna("cae_app_runtime", columna)).Should().BeFalse($"{columna}: ni el Tenant, ni la identidad, ni la clave se reescriben");
        foreach (var rol in new[] { "cae_app_soporte", "cae_app_aprovisionamiento" })
            foreach (var privilegio in new[] { "SELECT", "INSERT", "UPDATE", "DELETE" })
                (await Tabla(rol, privilegio)).Should().BeFalse($"{rol}: {privilegio}");
    }

    [Fact]
    public async Task Otro_Tenant_TCE_ve_cero_filas_y_no_toca_las_del_primero()
    {
        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            (await contexto.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
            (await contexto.ActividadesContrato.IgnoreQueryFilters().Select(a => a.Id).ToListAsync()).Should().Equal([_actividadContrato]);
            (await contexto.RiesgosContrato.IgnoreQueryFilters().Select(r => r.Id).ToListAsync()).Should().Equal([_riesgoContrato]);
            (await contexto.AjustesRequisitoContrato.IgnoreQueryFilters().Select(a => a.Id).ToListAsync())
                .Should().BeEquivalentTo([_modificacion, _inclusion, _ajusteDelQueSube]);
        }

        await using (var contexto = Contexto(_tceY.Id, _usuarioY))
        {
            (await contexto.ActividadesContrato.IgnoreQueryFilters().CountAsync()).Should().Be(0, "RLS, sin el filtro de EF");
            (await contexto.RiesgosContrato.IgnoreQueryFilters().CountAsync()).Should().Be(0);
            (await contexto.AjustesRequisitoContrato.IgnoreQueryFilters().CountAsync()).Should().Be(0);
            (await contexto.Database.ExecuteSqlRawAsync(
                    "UPDATE \"RiesgosContrato\" SET \"Validado\" = true, \"ValidadoPorUsuarioId\" = {0}, \"ValidadoEnUtc\" = now() WHERE \"Id\" = {1}",
                    _usuarioY, _riesgoContrato))
                .Should().Be(0, "la RLS no deja al Tenant Y validar un riesgo del X");
            (await contexto.Database.ExecuteSqlRawAsync(
                    "UPDATE \"AjustesRequisitoContrato\" SET \"VigenteHasta\" = {0} WHERE \"Id\" = {1}", Hoy, _modificacion))
                .Should().Be(0, "ni retirar un ajuste del X");
        }
    }

    [Fact]
    public async Task Las_FK_compuestas_rechazan_un_contrato_un_requisito_o_un_tipo_de_otro_Tenant()
    {
        var intentos = new Func<object>[]
        {
            () => ActividadContrato.Anadir(_contratoX, _actividad, _usuarioY),
            () => RiesgoContrato.Proponer(_contratoX, _riesgo, _usuarioY),
            () => AjusteRequisitoContrato.Modificar(_contratoY, _requisitoX, _tipoX, SinBloqueo, "Requisito ajeno", _usuarioY, Hoy, null, Hoy),
            () => AjusteRequisitoContrato.Incluir(_contratoY, _tipoX, Inclusion, "Tipo ajeno", _usuarioY, Hoy, null, Hoy),
            () => AjusteRequisitoContrato.Incluir(_contratoX, _tipoY, Inclusion, "Contrato ajeno", _usuarioY, Hoy, null, Hoy),
        };

        foreach (var intento in intentos)
        {
            await using var contexto = Contexto(_tceY.Id, _usuarioY);
            contexto.Add(intento());

            var fallo = await FluentActions.Awaiting(() => contexto.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();

            fallo.Which.InnerException.Should().BeOfType<PostgresException>()
                .Which.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation, intento.Method.Name);
        }

        // Control: con su propio contrato y su propio tipo, el Tenant Y sí escribe.
        await using (var contexto = Contexto(_tceY.Id, _usuarioY))
        {
            contexto.AjustesRequisitoContrato.Add(
                AjusteRequisitoContrato.Incluir(_contratoY, _tipoY, Inclusion, "Exigencia propia", _usuarioY, Hoy, null, Hoy));
            contexto.ActividadesContrato.Add(ActividadContrato.Anadir(_contratoY, _actividad, _usuarioY));
            (await contexto.SaveChangesAsync()).Should().Be(2);
        }
    }

    [Theory]
    [InlineData("Clase", "'Excluir'", "CK_AjustesRequisitoContrato_Clase")]
    [InlineData("TipoDocumentoId", "@tipo", "CK_AjustesRequisitoContrato_ColumnasSegunClase")]
    [InlineData("BloqueaAcceso", "NULL", "CK_AjustesRequisitoContrato_ModificaAlgo")]
    [InlineData("VigenciaMeses", "6", "CK_AjustesRequisitoContrato_VigenciaSiFija")]
    [InlineData("ModoVigencia", "'Fija'", "CK_AjustesRequisitoContrato_VigenciaSiFija")]
    [InlineData("ToleranciaDias", "-1", "CK_AjustesRequisitoContrato_Tolerancia")]
    [InlineData("Motivo", "'   '", "CK_AjustesRequisitoContrato_Motivo")]
    [InlineData("VigenteHasta", "@ayerDelInicio", "CK_AjustesRequisitoContrato_Vigencia")]
    [InlineData("NivelOrigenRequisito", "'N4'", "CK_AjustesRequisitoContrato_NivelOrigen")]
    [InlineData("BloqueaPago", "true", "CK_AjustesRequisitoContrato_AtributosDeInclusion")]
    [InlineData("BloqueaPago", "false", "CK_AjustesRequisitoContrato_AtributosDeInclusion")]
    [InlineData("AmbitoDocumento", "'GeneralTec'", "CK_AjustesRequisitoContrato_AtributosDeInclusion")]
    [InlineData("Criterio", "'Criterio suelto'", "CK_AjustesRequisitoContrato_AtributosDeInclusion")]
    public async Task La_base_rechaza_una_modificacion_invalida_aunque_se_salte_el_dominio(string columna, string valor, string restriccion)
    {
        var fallo = await InsertarAjusteAsync(_modificacion, columna, valor);

        fallo.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        fallo.ConstraintName.Should().Be(restriccion);
    }

    [Theory]
    [InlineData("NivelOrigenRequisito", "'N1'", "CK_AjustesRequisitoContrato_InclusionCompletaN3")]
    [InlineData("BloqueaAcceso", "NULL", "CK_AjustesRequisitoContrato_InclusionCompletaN3")]
    [InlineData("Entidad", "NULL", "CK_AjustesRequisitoContrato_ColumnasSegunClase")]
    [InlineData("RequisitoId", "@requisito", "CK_AjustesRequisitoContrato_ColumnasSegunClase")]
    [InlineData("Entidad", "'Persona'", "CK_AjustesRequisitoContrato_Entidad")]
    [InlineData("ToleranciaDias", "0", "CK_AjustesRequisitoContrato_Tolerancia")]
    [InlineData("TiposContratacion", "64", "CK_AjustesRequisitoContrato_TiposContratacion")]
    [InlineData("BloqueaPago", "NULL", "CK_AjustesRequisitoContrato_AtributosDeInclusion")]
    [InlineData("AmbitoDocumento", "NULL", "CK_AjustesRequisitoContrato_AtributosDeInclusion")]
    [InlineData("AmbitoDocumento", "'Global'", "CK_AjustesRequisitoContrato_AmbitoDocumento")]
    public async Task La_base_rechaza_una_inclusion_invalida_aunque_se_salte_el_dominio(string columna, string valor, string restriccion)
    {
        var fallo = await InsertarAjusteAsync(_inclusion, columna, valor);

        fallo.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        fallo.ConstraintName.Should().Be(restriccion);
    }

    [Fact]
    public async Task Una_inclusion_guarda_y_edita_bajo_el_runtime_su_bloqueo_de_pago_ambito_y_criterio()
    {
        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            var guardada = await contexto.AjustesRequisitoContrato.AsNoTracking().SingleAsync(a => a.Id == _inclusion);
            guardada.BloqueaPago.Should().BeTrue();
            guardada.AmbitoDocumento.Should().Be(AmbitoDocumentoRequisito.EspecificoTce);
            guardada.Criterio.Should().Be("Firmado por el Trabajador");

            var modificacion = await contexto.AjustesRequisitoContrato.AsNoTracking().SingleAsync(a => a.Id == _modificacion);
            modificacion.BloqueaPago.Should().BeNull();
            modificacion.AmbitoDocumento.Should().BeNull();
            modificacion.Criterio.Should().BeNull();
        }

        // Se edita una inclusión que aún no ha empezado: en una ya empezada los valores no cambian (B15b-5, D-1 a; lo prueba
        // RetirarConFechaEsquemaBajoRuntimeTests).
        var futura = AjusteRequisitoContrato.Incluir(
            _contratoX, _tipoDelQueSube, Inclusion, "Exigencia del contrato", _usuarioX, Hoy.AddDays(5), null, Hoy);
        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            contexto.AjustesRequisitoContrato.Add(futura);
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            var inclusion = await contexto.AjustesRequisitoContrato.SingleAsync(a => a.Id == futura.Id);
            inclusion.EditarInclusion(
                _tipoDelQueSube,
                Inclusion with { BloqueaPago = false, AmbitoDocumento = AmbitoDocumentoRequisito.EspecificoCentro, Criterio = null },
                "Exigencia del contrato", Hoy.AddDays(5), null, Hoy);
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            var editada = await contexto.AjustesRequisitoContrato.AsNoTracking().SingleAsync(a => a.Id == futura.Id);
            editada.BloqueaPago.Should().BeFalse("el runtime tiene UPDATE de la columna");
            editada.AmbitoDocumento.Should().Be(AmbitoDocumentoRequisito.EspecificoCentro);
            editada.Criterio.Should().BeNull();
        }
    }

    [Fact]
    public async Task La_mascara_de_contratacion_solo_acota_a_Trabajadores_tambien_en_la_base()
    {
        var fallo = await InsertarAjusteAsync(_inclusion, "Entidad", "'Empresa', \"TiposContratacion\" = 2");

        fallo.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        fallo.ConstraintName.Should().Be("CK_AjustesRequisitoContrato_TiposContratacion");
    }

    [Theory]
    [InlineData("\"Validado\" = true", "CK_RiesgosContrato_ValidacionCompleta")]
    [InlineData("\"Validado\" = true, \"ValidadoPorUsuarioId\" = gen_random_uuid()", "CK_RiesgosContrato_ValidacionCompleta")]
    [InlineData("\"ValidadoEnUtc\" = now()", "CK_RiesgosContrato_ValidacionCompleta")]
    [InlineData("\"Descartado\" = true", "CK_RiesgosContrato_DescarteCompleto")]
    [InlineData("\"DescartadoPorUsuarioId\" = gen_random_uuid()", "CK_RiesgosContrato_DescarteCompleto")]
    [InlineData(
        "\"Validado\" = true, \"ValidadoPorUsuarioId\" = gen_random_uuid(), \"ValidadoEnUtc\" = now(), " +
        "\"Descartado\" = true, \"DescartadoPorUsuarioId\" = gen_random_uuid(), \"DescartadoEnUtc\" = now()",
        "CK_RiesgosContrato_UnaDecision")]
    [InlineData("\"DescripcionOtro\" = '  '", "CK_RiesgosContrato_DescripcionOtro")]
    public async Task Una_decision_sobre_un_riesgo_sin_quien_o_cuando_o_doble_se_rechaza(string asignacion, string restriccion)
    {
        await using var propietario = await PropietarioAsync();
        await using var orden = new NpgsqlCommand($"UPDATE \"RiesgosContrato\" SET {asignacion} WHERE \"Id\" = @id", propietario);
        orden.Parameters.AddWithValue("id", _riesgoContrato);

        var fallo = await FluentActions.Awaiting(() => orden.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();

        fallo.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        fallo.Which.ConstraintName.Should().Be(restriccion);
    }

    [Fact]
    public async Task El_riesgo_otro_se_repite_con_otro_texto_pero_no_con_el_mismo()
    {
        var otro = RiesgoCatalogo.Otro("b15-otro", "Otro riesgo");
        await using (var contexto = Contexto(_tceX.Id))
        {
            contexto.CatalogoRiesgos.Add(otro);
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            contexto.RiesgosContrato.AddRange(
                RiesgoContrato.Proponer(_contratoX, otro, _usuarioX, "Atmósfera explosiva"),
                RiesgoContrato.Proponer(_contratoX, otro, _usuarioX, "Radiación ionizante"));
            (await contexto.SaveChangesAsync()).Should().Be(2);
        }

        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            contexto.RiesgosContrato.Add(RiesgoContrato.Proponer(_contratoX, otro, _usuarioX, "Atmósfera explosiva"));

            var fallo = await FluentActions.Awaiting(() => contexto.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();

            fallo.Which.InnerException.Should().BeOfType<PostgresException>()
                .Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Validar_o_descartar_un_riesgo_bajo_el_runtime_guarda_quien_y_cuando(bool validar)
    {
        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            var riesgo = await contexto.RiesgosContrato.SingleAsync(r => r.Id == _riesgoContrato);
            (validar ? riesgo.Validar(_usuarioX, DateTime.UtcNow) : riesgo.Descartar(_usuarioX, DateTime.UtcNow)).Should().BeTrue();
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            var riesgo = await contexto.RiesgosContrato.AsNoTracking().SingleAsync(r => r.Id == _riesgoContrato);
            riesgo.Validado.Should().Be(validar);
            riesgo.Descartado.Should().Be(!validar);
            (validar ? riesgo.ValidadoPorUsuarioId : riesgo.DescartadoPorUsuarioId).Should().Be(_usuarioX);
            (validar ? riesgo.ValidadoEnUtc : riesgo.DescartadoEnUtc).Should().NotBeNull();
        }
    }

    [Fact]
    public async Task La_misma_Actividad_o_el_mismo_riesgo_no_estan_dos_veces_en_un_contrato()
    {
        // La Actividad, por la exclusión sobre su periodo (B15b-5: una cerrada se puede volver a añadir); el riesgo, por el
        // índice único.
        foreach (var (repetido, error) in new (Func<object>, string)[]
                 {
                     (() => ActividadContrato.Anadir(_contratoX, _actividad, _usuarioX), PostgresErrorCodes.ExclusionViolation),
                     (() => RiesgoContrato.Proponer(_contratoX, _riesgo, _usuarioX), PostgresErrorCodes.UniqueViolation),
                 })
        {
            await using var contexto = Contexto(_tceX.Id, _usuarioX);
            contexto.Add(repetido());

            var fallo = await FluentActions.Awaiting(() => contexto.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();

            fallo.Which.InnerException.Should().BeOfType<PostgresException>()
                .Which.SqlState.Should().Be(error);
        }
    }

    [Fact]
    public async Task Solo_un_ajuste_por_clave_esta_vigente_cada_dia()
    {
        async Task<PostgresException?> GuardarAsync(AjusteRequisitoContrato ajuste)
        {
            await using var contexto = Contexto(_tceX.Id, _usuarioX);
            contexto.AjustesRequisitoContrato.Add(ajuste);
            try
            {
                await contexto.SaveChangesAsync();
                return null;
            }
            catch (DbUpdateException e) when (e.InnerException is PostgresException pg)
            {
                return pg;
            }
        }

        // Las dos sembradas no tienen fin: otra que empiece dentro de un mes se solapa.
        var otraModificacion = await GuardarAsync(AjusteRequisitoContrato.Modificar(
            _contratoX, _requisitoX, _tipoX, SinBloqueo, "Solapa", _usuarioX, Hoy.AddDays(30), null, Hoy));
        otraModificacion!.SqlState.Should().Be(PostgresErrorCodes.ExclusionViolation);
        otraModificacion.ConstraintName.Should().Be("EX_AjustesRequisitoContrato_UnaModificacionVigente");

        var otraInclusion = await GuardarAsync(AjusteRequisitoContrato.Incluir(
            _contratoX, _tipoX, Inclusion, "Solapa", _usuarioX, Hoy.AddDays(30), null, Hoy));
        otraInclusion!.SqlState.Should().Be(PostgresErrorCodes.ExclusionViolation);
        otraInclusion.ConstraintName.Should().Be("EX_AjustesRequisitoContrato_UnaInclusionVigente");

        // Retirada hoy, la modificación sigue vigente hoy (fin inclusivo): la que la sustituye empieza mañana, no hoy.
        DateOnly hoy;
        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            // El disparador usa el now() de esta misma transacción.
            await using var transaccion = await contexto.Database.BeginTransactionAsync();
            hoy = await contexto.Database.SqlQueryRaw<DateOnly>("SELECT (now() AT TIME ZONE 'Europe/Madrid')::date AS \"Value\"").SingleAsync();
            (await contexto.AjustesRequisitoContrato.SingleAsync(a => a.Id == _modificacion)).Retirar(hoy);
            await contexto.SaveChangesAsync();
            await transaccion.CommitAsync();
        }
        (await GuardarAsync(AjusteRequisitoContrato.Modificar(
            _contratoX, _requisitoX, _tipoX, SinBloqueo, "Desde hoy", _usuarioX, hoy, null, hoy)))
            !.SqlState.Should().Be(PostgresErrorCodes.ExclusionViolation);
        (await GuardarAsync(AjusteRequisitoContrato.Modificar(
            _contratoX, _requisitoX, _tipoX, SinBloqueo, "Desde mañana", _usuarioX, hoy.AddDays(1), null, hoy)))
            .Should().BeNull("control: sin solape la base la acepta");
    }

    [Fact]
    public async Task Las_plantillas_por_Actividad_y_por_riesgo_de_otro_Tenant_TCE_no_llegan_aunque_compartan_el_catalogo()
    {
        // B-15b: ActividadId y RiesgoId son del catálogo base global, el mismo para todos los Tenants TCE. La aptitud Inbound lee
        // las plantillas por esos ids con IPlantillasRequisitosQueryContext: lo que deja fuera las del Tenant TCE Y es la RLS (y
        // el filtro global de Tenant), no la consulta. Aquí se quita el filtro para probar la RLS sola bajo cae_app_runtime.
        Guid deX;
        Guid[] deY;
        await using (var contexto = Contexto(_tceX.Id))
        {
            var porActividad = PlantillaRequisitos.ParaActividad(_actividad);
            porActividad.AnadirRequisito(_tipoX, null, Basicos);
            contexto.PlantillasRequisitos.Add(porActividad);
            await contexto.SaveChangesAsync();
            deX = porActividad.Id;
        }

        await using (var contexto = Contexto(_tceY.Id))
        {
            var porActividad = PlantillaRequisitos.ParaActividad(_actividad);
            porActividad.AnadirRequisito(_tipoY, null, Basicos);
            var porRiesgo = PlantillaRequisitos.ParaRiesgo(_riesgo);
            porRiesgo.AnadirRequisito(_tipoY, null, Basicos);
            contexto.PlantillasRequisitos.AddRange(porActividad, porRiesgo);
            await contexto.SaveChangesAsync();
            deY = [porActividad.Id, porRiesgo.Id];
        }

        await using var runtime = Contexto(_tceX.Id, _usuarioX);
        (await runtime.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
        var consulta = (IPlantillasRequisitosQueryContext)runtime;
        (await consulta.PlantillasRequisitos.IgnoreQueryFilters()
                .Where(p => p.ActividadId == _actividad.Id || p.RiesgoId == _riesgo.Id)
                .Select(p => p.Id).ToListAsync())
            .Should().Equal([deX], "la plantilla del Tenant TCE Y para la misma Actividad o el mismo riesgo no llega al Tenant TCE X");
        (await consulta.RequisitosPlantilla.IgnoreQueryFilters().CountAsync(r => deY.Contains(r.PlantillaId)))
            .Should().Be(0, "ni sus requisitos");
    }

    [Fact]
    public async Task El_nivel_del_requisito_se_propaga_al_ajuste_y_subir_a_N1_no_se_prohibe_en_la_base()
    {
        await using var contexto = Contexto(_tceX.Id, _usuarioX);

        (await contexto.Database.ExecuteSqlRawAsync(
                "UPDATE \"RequisitosPlantilla\" SET \"Origen\" = 'LegalN1', \"NivelOrigen\" = 'N1' WHERE \"Id\" = {0}", _requisitoQueSube.Id))
            .Should().Be(1, "la base no lo prohíbe: un ajuste anterior que relajaría el N1 lo ignora la resolución por capas (B-15b)");

        (await contexto.AjustesRequisitoContrato.AsNoTracking().SingleAsync(a => a.Id == _ajusteDelQueSube))
            .NivelOrigenRequisito.Should().Be(NivelExigencia.N1, "la FK con ON UPDATE CASCADE copia el nivel");
    }

    [Fact]
    public async Task El_pais_de_la_Empresa_contratista_se_guarda_en_mayusculas_y_la_base_rechaza_otro_formato()
    {
        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            var contrato = await contexto.ContratosAcceso.SingleAsync(c => c.Id == _contratoX);
            contrato.FijarPaisEmpresaContratista("pt").Should().BeTrue();
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            (await contexto.ContratosAcceso.AsNoTracking().SingleAsync(c => c.Id == _contratoX)).PaisEmpresaContratista.Should().Be("PT");

            foreach (var pais in new[] { "pt", "P1", "P" })
            {
                var fallo = await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlRawAsync(
                        "UPDATE \"ContratosAcceso\" SET \"PaisEmpresaContratista\" = {0} WHERE \"Id\" = {1}", pais, _contratoX))
                    .Should().ThrowAsync<PostgresException>();
                fallo.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation, pais);
                fallo.Which.ConstraintName.Should().Be("CK_ContratosAcceso_PaisEmpresaContratista");
            }
        }
    }

    /// <summary>
    /// Copia como propietario la fila <paramref name="origen"/> con un Id nuevo y <paramref name="columna"/> =
    /// <paramref name="valor"/> (un literal SQL, o <c>@tipo</c>, <c>@requisito</c> o <c>@ayerDelInicio</c>), y devuelve el
    /// error de la base. La copia también solaparía con su origen, pero PostgreSQL comprueba los CHECK antes que la
    /// exclusión: el error es el del CHECK que se busca.
    /// </summary>
    private async Task<PostgresException> InsertarAjusteAsync(Guid origen, string columna, string valor)
    {
        await using var propietario = await PropietarioAsync();
        await using var orden = new NpgsqlCommand(
            $"""
            CREATE TEMP TABLE copia AS SELECT * FROM "AjustesRequisitoContrato" WHERE "Id" = @origen;
            UPDATE copia SET "Id" = gen_random_uuid();
            UPDATE copia SET "{columna}" = {valor};
            INSERT INTO "AjustesRequisitoContrato" SELECT * FROM copia;
            """, propietario);
        orden.Parameters.AddWithValue("origen", origen);
        orden.Parameters.AddWithValue("tipo", _tipoX.Id);
        orden.Parameters.AddWithValue("requisito", _requisitoX.Id);
        orden.Parameters.AddWithValue("ayerDelInicio", Hoy.AddDays(-1));

        var fallo = await FluentActions.Awaiting(() => orden.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
        return fallo.Which;
    }

    private async Task<NpgsqlConnection> PropietarioAsync()
    {
        var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        return conexion;
    }

    private static void Cuenta(CaeManagerDbContext contexto, Guid id, Guid tenantId, Guid rolId)
    {
        contexto.Users.Add(new ApplicationUser
        {
            Id = id,
            TenantId = tenantId,
            UserName = $"{id:N}@caemanager.local",
            NormalizedUserName = $"{id:N}@CAEMANAGER.LOCAL",
            Email = $"{id:N}@caemanager.local",
            NormalizedEmail = $"{id:N}@CAEMANAGER.LOCAL",
            NombreCompleto = "Usuario",
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString()
        });
        contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = rolId });
    }

    // Sin usuario: identidad propietaria (siembra y lectura de control). Con usuario: cae_app_runtime con contexto firmado.
    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null)
    {
        ICurrentUserService? usuarioActual = usuario is { } id ? new CurrentUserServiceFalso(id, Roles.GestorCae, tenantOrigenId: tenantId) : null;
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuarioActual is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (usuarioActual is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(),
                usuarioActual, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
