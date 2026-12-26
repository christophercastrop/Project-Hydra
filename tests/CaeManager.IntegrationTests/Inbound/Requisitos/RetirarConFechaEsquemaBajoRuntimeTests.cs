using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActividadesContrato;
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
using CaeManager.Infrastructure.Inbound.Persistence;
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
/// Esquema de B15b-5, «retirar con fecha, sin borrado» (migración <c>RetirarConFechaAjustesYActividadesContrato</c>), bajo
/// <c>cae_app_runtime</c> con contexto firmado del Tenant TCE, o con la identidad propietaria donde el runtime no tiene
/// privilegio: los dos disparadores valen para cualquier rol. Ajustes: la anulación va completa; nace sin anular; solo se anula
/// lo que aún no ha empezado; lo anulado no cambia; en lo ya empezado solo se mueve el fin, nunca a antes de hoy, y el de lo ya
/// acabado no se mueve; lo futuro se edita, sin que su inicio llegue a hoy; anulación y cierre llevan la hora en que se
/// escriben; la copia del nivel del requisito llega también a lo anulado; las exclusiones no
/// cuentan lo anulado. Actividades: cierre completo, fin con cierre y no anterior al inicio; nace abierta, solo cambia al
/// cerrarse y el cierre se escribe una sola vez, con cualquier fin (D-2 no está en la base); la misma Actividad no vale dos
/// veces el mismo día salvo anulada. Y el UPDATE por columnas del runtime. Lo que la lectura del Tenant TEC hace con todo ello lo
/// prueba <c>RequerimientosTecPorCapasBajoRuntimeTests</c>.
/// <para>
/// Fechas con días de margen: el día de los disparadores sale de <c>now()</c> en Madrid y el de la prueba de
/// <see cref="CaeManager.Domain.Common.DiaDeNegocio"/>, calculado al cargar la clase. El borde exacto (hoy, mañana) no admite
/// margen: se calcula en la propia sentencia (<see cref="HoyEnLaBase"/>), con el mismo <c>now()</c> que el disparador. Un
/// handler que escribe el borde toma su reloj del <c>now()</c> de su transacción (<see cref="RelojDeLaTransaccion"/>), nunca
/// de <see cref="Hoy"/>: la medianoche de Madrid puede caer entre la carga de la clase y el test.
/// </para>
/// </summary>
public class RetirarConFechaEsquemaBajoRuntimeTests : IAsyncLifetime
{
    private static readonly DateOnly Hoy = CaeManager.Domain.Common.DiaDeNegocio.Hoy();

    private static readonly AtributosRequisito Basicos = new(
        OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, VigenciaMeses: null, ToleranciaDias: null,
        BloqueaAcceso: true, Criterio: null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
        AmbitoDocumentoRequisito.GeneralTec);

    private static readonly AtributosInclusionRequisito Inclusion = new(
        ModoVigenciaRequisito.LaPoneElDocumento, VigenciaMeses: null, ToleranciaDias: null, BloqueaAcceso: true,
        TiposContratacion.Todos, BloqueaPago: false, Criterio: null, AmbitoDocumentoRequisito.GeneralTec);

    private static readonly ValoresModificadosRequisito SinBloqueo = new(null, null, null, BloqueaAcceso: false);

    private const string Anular =
        "\"AnuladoEnUtc\" = now(), \"AnuladoPorUsuarioId\" = gen_random_uuid(), \"MotivoAnulacion\" = 'Ya no hace falta'";

    private const string Cerrar =
        "\"CerradaEnUtc\" = now(), \"CerradaPorUsuarioId\" = gen_random_uuid(), \"MotivoCierre\" = 'Fin de los trabajos'";

    /// <summary>El día de negocio que usan los disparadores, calculado en la propia sentencia: para probar el borde de hoy.</summary>
    private const string HoyEnLaBase = "(now() AT TIME ZONE 'Europe/Madrid')::date";

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Tenant TCE de retirar con fecha");
    private readonly Guid _usuario = Guid.NewGuid();

    private Guid _contrato;
    private RequisitoPlantilla _requisito = null!;
    private RequisitoPlantilla _queSube = null!;
    private TipoDocumento _tipo = null!;
    private TipoDocumento _tipoQueSube = null!;
    private ActividadCatalogo _soldadura = null!;
    private ActividadCatalogo _pintura = null!;
    private Guid _soldaduraEnContrato;

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto())
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.Add(_tce);
            var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
            contexto.Users.Add(new ApplicationUser
            {
                Id = _usuario,
                TenantId = _tce.Id,
                UserName = $"{_usuario:N}@caemanager.local",
                NormalizedUserName = $"{_usuario:N}@CAEMANAGER.LOCAL",
                Email = $"{_usuario:N}@caemanager.local",
                NormalizedEmail = $"{_usuario:N}@CAEMANAGER.LOCAL",
                NombreCompleto = "Usuario",
                EmailConfirmed = true,
                SecurityStamp = Guid.NewGuid().ToString(),
                ConcurrencyStamp = Guid.NewGuid().ToString()
            });
            contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _usuario, RoleId = roles[Roles.GestorCae] });
            _soldadura = new ActividadCatalogo("b15b5-soldadura", "Soldadura");
            _pintura = new ActividadCatalogo("b15b5-pintura", "Pintura");
            contexto.CatalogoActividades.AddRange(_soldadura, _pintura);
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = Contexto())
        {
            var cliente = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
            var contratista = new Empresa("Empresa contratista", "B10380194");
            contexto.Empresas.AddRange(cliente, contratista);
            var centro = new Centro(cliente.Id, cliente.Id, "Centro");
            contexto.Centros.Add(centro);
            _tipo = new TipoDocumento("Formación", null, false, 0, AmbitoAplicacion.Trabajador);
            _tipoQueSube = new TipoDocumento("Carné", null, false, 1, AmbitoAplicacion.Trabajador);
            contexto.TiposDocumento.AddRange(_tipo, _tipoQueSube);
            await contexto.SaveChangesAsync();

            var baseN2 = new RequisitoBase("b15b5-n2", "Base N2", "Convenio", NivelExigencia.N2);
            contexto.CatalogoRequisitosBase.Add(baseN2);
            var plantilla = PlantillaRequisitos.ParaCentro(centro.Id);
            _requisito = plantilla.AnadirRequisito(_tipo, null, Basicos);
            _queSube = plantilla.AnadirRequisito(_tipoQueSube, baseN2, Basicos with { Origen = OrigenRequisito.Convenio });
            contexto.PlantillasRequisitos.Add(plantilla);
            var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, Hoy.AddDays(-30), null, null);
            contexto.ContratosAcceso.Add(contrato);
            await contexto.SaveChangesAsync();
            _contrato = contrato.Id;
        }

        _soldaduraEnContrato = await AnadirActividadAsync(_soldadura, desde: null);
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Theory]
    [InlineData("AjustesRequisitoContrato", "\"AnuladoEnUtc\" = now()", "CK_AjustesRequisitoContrato_AnulacionCompleta")]
    [InlineData("AjustesRequisitoContrato", "\"AnuladoPorUsuarioId\" = gen_random_uuid()", "CK_AjustesRequisitoContrato_AnulacionCompleta")]
    [InlineData("AjustesRequisitoContrato", "\"AnuladoEnUtc\" = now(), \"AnuladoPorUsuarioId\" = gen_random_uuid(), \"MotivoAnulacion\" = '   '",
        "CK_AjustesRequisitoContrato_AnulacionCompleta")]
    [InlineData("ActividadesContrato", "\"CerradaEnUtc\" = now()", "CK_ActividadesContrato_CierreCompleto")]
    [InlineData("ActividadesContrato", "\"MotivoCierre\" = 'Sin quién ni cuándo'", "CK_ActividadesContrato_CierreCompleto")]
    [InlineData("ActividadesContrato", "\"CerradaEnUtc\" = now(), \"CerradaPorUsuarioId\" = gen_random_uuid(), \"MotivoCierre\" = '  '",
        "CK_ActividadesContrato_CierreCompleto")]
    [InlineData("ActividadesContrato", "\"VigenteHasta\" = @fin + 10", "CK_ActividadesContrato_FinExigeCierre")]
    [InlineData("ActividadesContrato", Cerrar + ", \"VigenteHasta\" = @fin", "CK_ActividadesContrato_Vigencia")]
    public async Task La_anulacion_y_el_cierre_van_completos_con_motivo_y_el_fin_no_antecede_al_inicio(
        string tabla, string asignacion, string restriccion)
    {
        // Un ajuste que aún no ha empezado y una Actividad abierta que empieza dentro de diez días: los disparadores dejan pasar
        // las dos transiciones y el CHECK es el que rechaza. El fin, dentro de cinco días, antes del inicio de la Actividad.
        var id = tabla == "AjustesRequisitoContrato"
            ? await ModificacionAsync(desdeDias: 5)
            : await AnadirActividadAsync(_pintura, desde: Hoy.AddDays(10));

        var fallo = await FallaAsync(() => ComoPropietarioAsync(
            $"UPDATE \"{tabla}\" SET {asignacion} WHERE \"Id\" = @id", ("id", id), ("fin", Hoy.AddDays(5))));

        fallo.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        fallo.ConstraintName.Should().Be(restriccion);
    }

    [Fact]
    public async Task Un_ajuste_que_aun_no_ha_empezado_se_anula_bajo_el_runtime_y_anulado_ya_no_cambia()
    {
        var ajuste = await ModificacionAsync(desdeDias: 5);

        (await ComoRuntimeAsync($"UPDATE \"AjustesRequisitoContrato\" SET {Anular}, \"Version\" = gen_random_uuid() WHERE \"Id\" = @id",
            ("id", ajuste))).Should().Be(1, "el runtime tiene UPDATE de las tres columnas de la anulación");

        foreach (var cambio in new[]
                 {
                     "\"VigenteHasta\" = @dia", "\"MotivoAnulacion\" = 'Otro motivo'", "\"Version\" = gen_random_uuid()",
                     // Desanular: lo anulado tampoco vuelve a contar.
                     "\"AnuladoEnUtc\" = NULL, \"AnuladoPorUsuarioId\" = NULL, \"MotivoAnulacion\" = NULL",
                 })
            (await FallaAsync(() => ComoRuntimeAsync(
                    $"UPDATE \"AjustesRequisitoContrato\" SET {cambio} WHERE \"Id\" = @id", ("id", ajuste), ("dia", Hoy.AddDays(9)))))
                .Should().Match<PostgresException>(e => e.SqlState == PostgresErrorCodes.CheckViolation && e.MessageText.Contains("está anulado"), cambio);
    }

    [Fact]
    public async Task Un_ajuste_ya_empezado_no_se_anula_y_anular_uno_futuro_no_cambia_nada_mas()
    {
        var empezado = await ModificacionAsync(desdeDias: -2);
        (await FallaAsync(() => ComoRuntimeAsync($"UPDATE \"AjustesRequisitoContrato\" SET {Anular} WHERE \"Id\" = @id", ("id", empezado))))
            .MessageText.Should().Contain("solo se anula uno que empieza después de hoy");

        var futuro = await ModificacionAsync(desdeDias: 5, requisito: _queSube);
        (await FallaAsync(() => ComoRuntimeAsync(
                $"UPDATE \"AjustesRequisitoContrato\" SET {Anular}, \"VigenteHasta\" = @dia WHERE \"Id\" = @id",
                ("id", futuro), ("dia", Hoy.AddDays(9)))))
            .MessageText.Should().Contain("no cambia nada más");
    }

    [Fact]
    public async Task En_un_ajuste_ya_empezado_solo_se_mueve_el_fin_y_nunca_a_antes_de_hoy()
    {
        var ajuste = await ModificacionAsync(desdeDias: -5);

        (await FallaAsync(() => ComoRuntimeAsync(
                "UPDATE \"AjustesRequisitoContrato\" SET \"VigenteHasta\" = @dia WHERE \"Id\" = @id", ("id", ajuste), ("dia", Hoy.AddDays(-2)))))
            .MessageText.Should().Contain("no se mueve a antes de hoy");
        foreach (var cambio in new[]
                 {
                     "\"BloqueaAcceso\" = true", "\"ToleranciaDias\" = 0", "\"Motivo\" = 'Otro motivo'", "\"VigenteDesde\" = @dia",
                     "\"VigenteHasta\" = @dia, \"BloqueaAcceso\" = true",
                 })
            (await FallaAsync(() => ComoRuntimeAsync(
                    $"UPDATE \"AjustesRequisitoContrato\" SET {cambio} WHERE \"Id\" = @id", ("id", ajuste), ("dia", Hoy.AddDays(3)))))
                .Should().Match<PostgresException>(e => e.MessageText.Contains("solo se mueve su fin"), cambio);

        // Control: el fin se adelanta a hoy o se alarga, también sin fin. Hoy, el de la base: el borde exacto no admite margen, y
        // el Hoy de la prueba se calcula al cargar la clase.
        foreach (var fin in new[] { "@dia", "NULL", HoyEnLaBase })
            (await ComoRuntimeAsync($"UPDATE \"AjustesRequisitoContrato\" SET \"VigenteHasta\" = {fin} WHERE \"Id\" = @id",
                ("id", ajuste), ("dia", Hoy.AddDays(3)))).Should().Be(1, $"fin {fin}");
    }

    [Fact]
    public async Task Un_ajuste_ya_acabado_no_mueve_su_fin_y_uno_futuro_se_edita()
    {
        // Acabado hace cinco días: lo crea el propietario (el dominio no deja crear un ajuste vencido; el disparador, sí).
        var acabado = await CopiarAjusteAsync(await ModificacionAsync(desdeDias: 5),
            "\"VigenteDesde\" = @desde, \"VigenteHasta\" = @hasta", ("desde", Hoy.AddDays(-20)), ("hasta", Hoy.AddDays(-5)));
        foreach (DateOnly? fin in new DateOnly?[] { null, Hoy.AddDays(3) })
            (await FallaAsync(() => ComoRuntimeAsync("UPDATE \"AjustesRequisitoContrato\" SET \"VigenteHasta\" = @dia WHERE \"Id\" = @id",
                    ("id", acabado), ("dia", (object?)fin ?? DBNull.Value))))
                .MessageText.Should().Contain("ya acabó");

        var futuro = await ModificacionAsync(desdeDias: 5, requisito: _queSube);
        (await ComoRuntimeAsync(
                "UPDATE \"AjustesRequisitoContrato\" SET \"BloqueaAcceso\" = true, \"Motivo\" = 'Otro motivo', \"VigenteDesde\" = @dia WHERE \"Id\" = @id",
                ("id", futuro), ("dia", Hoy.AddDays(7))))
            .Should().Be(1, "lo que aún no ha empezado no tiene nada vivido");
    }

    [Fact]
    public async Task Un_ajuste_futuro_solo_mueve_su_inicio_a_otro_dia_despues_de_hoy()
    {
        // Llevar el inicio de un ajuste futuro a hoy o antes reescribiría días ya vividos: el mismo umbral que la anulación.
        var futuro = await ModificacionAsync(desdeDias: 5);
        foreach (var inicio in new[] { "@dia", HoyEnLaBase })
            (await FallaAsync(() => ComoRuntimeAsync(
                    $"UPDATE \"AjustesRequisitoContrato\" SET \"VigenteDesde\" = {inicio} WHERE \"Id\" = @id", ("id", futuro), ("dia", Hoy.AddDays(-30)))))
                .Should().Match<PostgresException>(e => e.SqlState == PostgresErrorCodes.CheckViolation
                                                        && e.MessageText.Contains("su inicio solo se mueve a otro día después de hoy"), inicio);

        // Control: a otro día futuro, y al primero que lo es (mañana en la base).
        foreach (var inicio in new[] { "@dia", HoyEnLaBase + " + 1" })
            (await ComoRuntimeAsync($"UPDATE \"AjustesRequisitoContrato\" SET \"VigenteDesde\" = {inicio} WHERE \"Id\" = @id",
                ("id", futuro), ("dia", Hoy.AddDays(9)))).Should().Be(1, inicio);
    }

    [Theory]
    [InlineData("AjustesRequisitoContrato")]
    [InlineData("ActividadesContrato")]
    public async Task La_anulacion_y_el_cierre_llevan_la_hora_en_que_se_escriben(string tabla)
    {
        var (id, hora, resto) = tabla == "AjustesRequisitoContrato"
            ? (await ModificacionAsync(desdeDias: 5), "AnuladoEnUtc",
                "\"AnuladoPorUsuarioId\" = gen_random_uuid(), \"MotivoAnulacion\" = 'Ya no hace falta'")
            : (_soldaduraEnContrato, "CerradaEnUtc", "\"CerradaPorUsuarioId\" = gen_random_uuid(), \"MotivoCierre\" = 'Fin de los trabajos'");

        foreach (var valor in new[] { "'2020-01-01T00:00:00Z'::timestamptz", "now() - interval '1 hour'", "now() + interval '1 hour'" })
            (await FallaAsync(() => ComoRuntimeAsync(
                    $"UPDATE \"{tabla}\" SET \"{hora}\" = {valor}, {resto} WHERE \"Id\" = @id", ("id", id))))
                .Should().Match<PostgresException>(e => e.SqlState == PostgresErrorCodes.CheckViolation
                                                        && e.MessageText.Contains("lleva la hora en que se escribe"), valor);

        // Control: la hora del reloj de la aplicación, que es la que pondrá el Command.
        (await ComoRuntimeAsync($"UPDATE \"{tabla}\" SET \"{hora}\" = @ahora, {resto} WHERE \"Id\" = @id",
            ("id", id), ("ahora", DateTime.UtcNow))).Should().Be(1);
    }

    [Fact]
    public async Task Un_ajuste_nace_sin_anular_y_la_copia_del_nivel_llega_tambien_al_anulado()
    {
        var futuro = await ModificacionAsync(desdeDias: 5, requisito: _queSube);
        (await FallaAsync(() => CopiarAjusteAsync(futuro, Anular + ", \"VigenteDesde\" = @desde", ("desde", Hoy.AddDays(30)))))
            .MessageText.Should().Contain("nace sin anular");

        await ComoRuntimeAsync($"UPDATE \"AjustesRequisitoContrato\" SET {Anular} WHERE \"Id\" = @id", ("id", futuro));
        (await ComoRuntimeAsync(
                "UPDATE \"RequisitosPlantilla\" SET \"Origen\" = 'LegalN1', \"NivelOrigen\" = 'N1' WHERE \"Id\" = @id", ("id", _queSube.Id)))
            .Should().Be(1, "un ajuste anulado no bloquea que el requisito cambie de nivel");
        await using var contexto = Contexto(_usuario);
        (await contexto.AjustesRequisitoContrato.AsNoTracking().SingleAsync(a => a.Id == futuro))
            .NivelOrigenRequisito.Should().Be(NivelExigencia.N1, "la FK con ON UPDATE CASCADE copia el nivel también en lo anulado");
    }

    [Fact]
    public async Task Las_exclusiones_no_cuentan_los_ajustes_anulados()
    {
        var modificacion = await ModificacionAsync(desdeDias: 5);
        var inclusion = await GuardarAsync(AjusteRequisitoContrato.Incluir(
            _contrato, _tipoQueSube, Inclusion, "Exigencia del contrato", _usuario, Hoy.AddDays(5), null, Hoy));

        // Sin anular, otro de la misma clave que se solapa se rechaza.
        (await FallaAsync(() => ModificacionAsync(desdeDias: 8))).ConstraintName
            .Should().Be("EX_AjustesRequisitoContrato_UnaModificacionVigente");
        (await FallaAsync(() => GuardarAsync(AjusteRequisitoContrato.Incluir(
                _contrato, _tipoQueSube, Inclusion, "Solapa", _usuario, Hoy.AddDays(8), null, Hoy))))
            .ConstraintName.Should().Be("EX_AjustesRequisitoContrato_UnaInclusionVigente");

        await ComoRuntimeAsync($"UPDATE \"AjustesRequisitoContrato\" SET {Anular} WHERE \"Id\" IN (@m, @i)", ("m", modificacion), ("i", inclusion));
        await ModificacionAsync(desdeDias: 5);
        await GuardarAsync(AjusteRequisitoContrato.Incluir(
            _contrato, _tipoQueSube, Inclusion, "Sustituye al anulado", _usuario, Hoy.AddDays(5), null, Hoy));
    }

    [Theory]
    [InlineData("AjustesRequisitoContrato", "AnuladoEnUtc", true)]
    [InlineData("AjustesRequisitoContrato", "AnuladoPorUsuarioId", true)]
    [InlineData("AjustesRequisitoContrato", "MotivoAnulacion", true)]
    [InlineData("AjustesRequisitoContrato", "AutorUsuarioId", false)]
    [InlineData("AjustesRequisitoContrato", "EstaEliminado", false)]
    [InlineData("ActividadesContrato", "VigenteHasta", true)]
    [InlineData("ActividadesContrato", "CerradaEnUtc", true)]
    [InlineData("ActividadesContrato", "CerradaPorUsuarioId", true)]
    [InlineData("ActividadesContrato", "MotivoCierre", true)]
    [InlineData("ActividadesContrato", "Version", true)]
    [InlineData("ActividadesContrato", "VigenteDesde", false)]
    [InlineData("ActividadesContrato", "ActividadId", false)]
    [InlineData("ActividadesContrato", "AnadidaPorUsuarioId", false)]
    [InlineData("ActividadesContrato", "EstaEliminado", false)]
    public async Task El_runtime_edita_solo_las_columnas_de_retirar_con_fecha_y_nadie_mas_las_toca(string tabla, string columna, bool edita)
    {
        await using var propietario = await PropietarioAsync();
        async Task<bool> Puede(string rol, string privilegio)
        {
            await using var orden = new NpgsqlCommand(
                $"SELECT has_column_privilege(@rol, 'public.\"{tabla}\"', @columna, @privilegio)", propietario);
            orden.Parameters.AddWithValue("rol", rol);
            orden.Parameters.AddWithValue("columna", columna);
            orden.Parameters.AddWithValue("privilegio", privilegio);
            return (bool)(await orden.ExecuteScalarAsync())!;
        }

        (await Puede("cae_app_runtime", "UPDATE")).Should().Be(edita, $"{tabla}.{columna}");
        foreach (var rol in new[] { "cae_app_soporte", "cae_app_aprovisionamiento" })
            foreach (var privilegio in new[] { "SELECT", "INSERT", "UPDATE" })
                (await Puede(rol, privilegio)).Should().BeFalse($"{rol}: {privilegio} de {tabla}.{columna}");
    }

    [Fact]
    public async Task Quitar_una_Actividad_no_traduce_otro_check_de_la_misma_fila_como_desfase()
    {
        await using var contexto = Contexto(_usuario);
        var version = await contexto.ActividadesContrato.Where(a => a.Id == _soldaduraEnContrato).Select(a => a.Version).SingleAsync();
        // El dominio recibe un motivo válido. Solo al guardar se provoca otro 23514, de la restricción de cierre completo.
        contexto.SavingChanges += (_, _) =>
            contexto.ChangeTracker.Entries<ActividadContrato>().Single().Property(a => a.MotivoCierre).CurrentValue = " ";
        await using var transaccion = await contexto.Database.BeginTransactionAsync();
        var comando = new QuitarActividadContratoCommand(_soldaduraEnContrato, Hoy.AddDays(2), "Fin de los trabajos", version);
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => EscrituraConFechaContrato.EjecutarAsync(
            contexto, comando, QuitarActividad(contexto, new RelojDeLaTransaccion(contexto))));
        error.InnerException.Should().BeOfType<PostgresException>().Which.ConstraintName.Should().Be("CK_ActividadesContrato_CierreCompleto");
    }

    [Theory]
    [InlineData(false, -6)]
    [InlineData(false, 6)]
    [InlineData(true, -6)]
    [InlineData(true, 6)]
    [InlineData(false, -5)]
    [InlineData(true, 5)]
    public async Task Al_cerrar_o_anular_una_Actividad_solo_se_rechaza_el_desfase_superior_a_cinco_minutos(bool anular, int minutos)
    {
        var id = anular ? await AnadirActividadAsync(_pintura, Hoy.AddDays(3)) : _soldaduraEnContrato;
        await using var contexto = Contexto(_usuario);
        (await contexto.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
        var version = await contexto.ActividadesContrato.Where(a => a.Id == id).Select(a => a.Version).SingleAsync();
        await using var transaccion = await contexto.Database.BeginTransactionAsync();
        var ahora = new RelojDeLaTransaccion(contexto).GetUtcNow().AddMinutes(minutos);
        var comando = new QuitarActividadContratoCommand(id, anular ? null : Hoy.AddDays(2), "Fin de los trabajos", version);
        PostgresException? rechazo = null;
        contexto.SaveChangesFailed += (_, fallo) => rechazo = fallo.Exception.InnerException as PostgresException;
        var resultado = await EscrituraConFechaContrato.EjecutarAsync(contexto, comando, QuitarActividad(contexto, new RelojFijo(ahora)));
        contexto.ChangeTracker.HasChanges().Should().BeFalse();
        await transaccion.CommitAsync();

        await using var lectura = Contexto(_usuario);
        var actividad = await lectura.ActividadesContrato.SingleAsync(a => a.Id == id);
        if (Math.Abs(minutos) == 5)
        {
            resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
            actividad.CerradaEnUtc.Should().Be(ahora.UtcDateTime);
            actividad.EstaAnulada.Should().Be(anular);
            actividad.VigenteHasta.Should().Be(comando.UltimoDia);
            return;
        }

        rechazo.Should().Match<PostgresException>(e => e.SqlState == PostgresErrorCodes.CheckViolation
            && e.Where != null && e.Where.Contains("actividad_contrato_cierre_inmutable("));
        resultado.Error.Codigo.Should().Be("ActividadContrato.Invalida");
        resultado.Error.Mensaje.Should().Be("No se pudo completar la acción. Inténtalo de nuevo.");
        actividad.Version.Should().Be(version);
        actividad.CerradaEnUtc.Should().BeNull();
        actividad.CerradaPorUsuarioId.Should().BeNull();
        actividad.MotivoCierre.Should().BeNull();
        actividad.VigenteHasta.Should().BeNull();
    }

    private QuitarActividadContratoCommandHandler QuitarActividad(CaeManagerDbContext contexto, TimeProvider reloj) =>
        new(new ContratoAccesoRepository(contexto), new ActividadContratoRepository(contexto), new AlcanceDatosServiceFalso(),
            new CurrentUserServiceFalso(_usuario, Roles.GestorCae, tenantOrigenId: _tce.Id), contexto, reloj,
            new AutorizacionInboundQuePermite(), new TenantActualAmbiental { TenantId = _tce.Id },
            new InvalidadorAlcanceInerte(), contexto, new TransaccionDeComando(contexto));

    [Fact]
    public async Task Una_Actividad_se_cierra_una_sola_vez_con_cualquier_fecha_y_cerrada_ya_no_cambia()
    {
        // D-2 (con qué fecha se quita una Actividad) no está en la base: un fin pasado entra.
        (await ComoRuntimeAsync($"UPDATE \"ActividadesContrato\" SET {Cerrar}, \"VigenteHasta\" = @dia, \"Version\" = gen_random_uuid() WHERE \"Id\" = @id",
            ("id", _soldaduraEnContrato), ("dia", Hoy.AddDays(-30)))).Should().Be(1);

        foreach (var cambio in new[]
                 {
                     "\"MotivoCierre\" = 'Otro motivo'", "\"VigenteHasta\" = @dia", "\"Version\" = gen_random_uuid()",
                     // Reabrir: una Actividad cerrada no vuelve a valer.
                     "\"VigenteHasta\" = NULL, \"CerradaEnUtc\" = NULL, \"CerradaPorUsuarioId\" = NULL, \"MotivoCierre\" = NULL",
                 })
            (await FallaAsync(() => ComoRuntimeAsync(
                    $"UPDATE \"ActividadesContrato\" SET {cambio} WHERE \"Id\" = @id", ("id", _soldaduraEnContrato), ("dia", Hoy.AddDays(9)))))
                .Should().Match<PostgresException>(e => e.SqlState == PostgresErrorCodes.CheckViolation && e.MessageText.Contains("está cerrada"), cambio);
    }

    [Fact]
    public async Task Una_Actividad_nace_abierta_y_abierta_solo_cambia_al_cerrarse()
    {
        foreach (var cambio in new[] { "\"VigenteDesde\" = @dia", "\"ActividadId\" = @pintura", "\"AnadidaPorUsuarioId\" = gen_random_uuid()" })
            (await FallaAsync(() => ComoPropietarioAsync(
                    $"UPDATE \"ActividadesContrato\" SET {cambio} WHERE \"Id\" = @id",
                    ("id", _soldaduraEnContrato), ("dia", Hoy.AddDays(3)), ("pintura", _pintura.Id))))
                .Should().Match<PostgresException>(e => e.MessageText.Contains("solo cambia al cerrarse"), cambio);

        (await FallaAsync(() => ComoPropietarioAsync(
                $"""
                INSERT INTO "ActividadesContrato" ("Id", "ContratoAccesoId", "ActividadId", "AnadidaPorUsuarioId", "TenantId", "Version",
                                                   "CreadoEnUtc", "EstaEliminado", "CerradaEnUtc", "CerradaPorUsuarioId", "MotivoCierre")
                VALUES (gen_random_uuid(), @contrato, @pintura, gen_random_uuid(), @tenant, gen_random_uuid(), now(), false,
                        now(), gen_random_uuid(), 'Fin de los trabajos')
                """, ("contrato", _contrato), ("pintura", _pintura.Id), ("tenant", _tce.Id))))
            .MessageText.Should().Contain("nace abierta");
    }

    [Fact]
    public async Task La_misma_Actividad_no_vale_dos_veces_el_mismo_dia_salvo_anulada()
    {
        const string Exclusion = "EX_ActividadesContrato_UnaVigentePorActividad";

        // Abierta y sin inicio, la Soldadura vale todos los días: otra desde dentro de diez días se solapa.
        (await FallaAsync(() => AnadirActividadAsync(_soldadura, Hoy.AddDays(10)))).ConstraintName.Should().Be(Exclusion);

        // Cerrada con fin dentro de cinco días: otra desde ese día se solapa (fin inclusivo) y desde el siguiente, no.
        await ComoRuntimeAsync($"UPDATE \"ActividadesContrato\" SET {Cerrar}, \"VigenteHasta\" = @dia WHERE \"Id\" = @id",
            ("id", _soldaduraEnContrato), ("dia", Hoy.AddDays(5)));
        (await FallaAsync(() => AnadirActividadAsync(_soldadura, Hoy.AddDays(5)))).ConstraintName.Should().Be(Exclusion);
        await AnadirActividadAsync(_soldadura, Hoy.AddDays(6));

        // Anulada (cerrada sin fin), la Pintura no cuenta: se vuelve a añadir sin inicio.
        var pintura = await AnadirActividadAsync(_pintura, desde: null);
        await ComoRuntimeAsync($"UPDATE \"ActividadesContrato\" SET {Cerrar} WHERE \"Id\" = @id", ("id", pintura));
        await AnadirActividadAsync(_pintura, desde: null);
    }

    /// <summary>
    /// El choque con las exclusiones, tal como lo lanza EF bajo el runtime, es lo que los Commands de B15b-5 traducen a un error
    /// de negocio (<see cref="CaeManager.Application.Inbound.ContratosAcceso.RetirarConFechaContrato.EsSolape"/>), no un 500. La
    /// Soldadura ya vale todos los días en el contrato; dos modificaciones abiertas del mismo requisito desde el mismo día se
    /// solapan seguro, haya o no otra antes.
    /// </summary>
    [Fact]
    public async Task El_choque_con_la_exclusion_bajo_el_runtime_es_el_solape_que_traducen_los_Commands()
    {
        var actividad = await FluentActions.Awaiting(() => AnadirActividadAsync(_soldadura, Hoy.AddDays(10)))
            .Should().ThrowAsync<DbUpdateException>();
        CaeManager.Application.Inbound.ContratosAcceso.RetirarConFechaContrato.EsSolape(actividad.Which).Should().BeTrue();

        var ajuste = await FluentActions.Awaiting(async () =>
            {
                await ModificacionAsync(40);
                await ModificacionAsync(40);
            })
            .Should().ThrowAsync<DbUpdateException>();
        CaeManager.Application.Inbound.ContratosAcceso.RetirarConFechaContrato.EsSolape(ajuste.Which).Should().BeTrue();
    }

    /// <summary>
    /// Cambiar un ajuste en vigor compuesto bajo el runtime, con RLS: el criterio de «la plantilla alcanza al contrato» se
    /// traduce a SQL y encuentra el requisito, y el original acaba hoy y el sustituto empieza mañana sin chocar con la exclusión.
    /// No fija el orden de los dos guardados (EF emite el UPDATE antes que el INSERT también en un guardado único): eso lo fija
    /// el test unitario del primer guardado.
    /// <para>
    /// El reloj del handler es el <c>now()</c> de su propia transacción (<see cref="RelojDeLaTransaccion"/>), el mismo que lee el
    /// disparador: los dos días de Madrid coinciden a cualquier hora, también en la primera hora de Madrid (23:00 a 00:00 UTC
    /// en invierno). Con un reloj fijo en el <see cref="Hoy"/> calculado al cargar la clase, la medianoche de Madrid entre la
    /// carga y este test dejaba al handler en el día anterior al de la base, y la base rechazaba el fin de ayer: es el fallo
    /// que reproduce <see cref="Cambiar_con_el_reloj_del_handler_en_el_dia_anterior_al_de_la_base_lo_rechaza_la_base_sin_escribir_nada"/>.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Cambiar_un_ajuste_en_vigor_bajo_el_runtime_lo_acaba_hoy_y_abre_el_sustituto_desde_manana()
    {
        var id = await ModificacionAsync(-5);
        var version = await VersionAsync(id);

        Guid sustitutoId;
        DateOnly hoyDeLaBase;
        await using (var contexto = Contexto(_usuario))
        {
            var reloj = new RelojDeLaTransaccion(contexto);
            var resultado = await CambiarAsync(contexto, reloj, id, version);

            resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
            sustitutoId = resultado.Valor;
            hoyDeLaBase = CaeManager.Domain.Common.DiaDeNegocio.De(
                reloj.Leido ?? throw new Xunit.Sdk.XunitException("El handler no leyó el reloj."));
        }

        await using var comprobacion = Contexto(_usuario);
        var ajustes = await comprobacion.Set<AjusteRequisitoContrato>().AsNoTracking()
            .Where(a => a.Id == id || a.Id == sustitutoId).ToListAsync();
        ajustes.Single(a => a.Id == id).VigenteHasta.Should().Be(hoyDeLaBase);
        ajustes.Single(a => a.Id == sustitutoId).VigenteDesde.Should().Be(hoyDeLaBase.AddDays(1));
    }

    /// <summary>
    /// Cambiar el ámbito de una inclusión sin empezar la anula y da de alta otra con el mismo periodo (CA-16): la base admite la
    /// anulación y la exclusión por periodo no cuenta la anulada.
    /// </summary>
    [Fact]
    public async Task Cambiar_el_ambito_de_una_inclusion_sin_empezar_bajo_el_runtime_la_anula_y_da_de_alta_otra()
    {
        var id = await GuardarAsync(AjusteRequisitoContrato.Incluir(
            _contrato, _tipo, Inclusion, "Visita puntual", _usuario, Hoy.AddDays(5), null, Hoy));
        var version = await VersionAsync(id);

        Guid nuevaId;
        await using (var contexto = Contexto(_usuario))
        {
            var resultado = await CambiarAsync(contexto, new RelojDeLaTransaccion(contexto), id, version,
                Inclusion with { AmbitoDocumento = AmbitoDocumentoRequisito.EspecificoCentro });
            resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
            nuevaId = resultado.Valor;
        }

        nuevaId.Should().NotBe(id);
        await using var comprobacion = Contexto(_usuario);
        var ajustes = await comprobacion.Set<AjusteRequisitoContrato>().AsNoTracking()
            .Where(a => a.Id == id || a.Id == nuevaId).ToListAsync();
        var anterior = ajustes.Single(a => a.Id == id);
        var nueva = ajustes.Single(a => a.Id == nuevaId);
        anterior.AnuladoEnUtc.Should().NotBeNull();
        (nueva.AnuladoEnUtc, nueva.AmbitoDocumento, nueva.VigenteDesde).Should().Be(
            ((DateTime?)null, (AmbitoDocumentoRequisito?)AmbitoDocumentoRequisito.EspecificoCentro, anterior.VigenteDesde));
    }

    /// <summary>
    /// El fallo de CI del 2026-12-05 a las 23:00:05 UTC (00:00:05 en Madrid), reproducido a cualquier hora: el handler cuenta
    /// un día de Madrid anterior al de la base (su reloj, a las 23:30 UTC de dos días antes del de la base, ya es el día
    /// anterior en Madrid), acaba el ajuste «hoy» según él y la base, con su día, lo rechaza: «no se mueve a antes de hoy». El
    /// disparador manda y falla cerrado; no se escribe nada, y el Command lo responde como error de dominio
    /// (<c>AjusteRequisitoContrato.DiaCambiado</c>), no como un 500.
    /// </summary>
    [Fact]
    public async Task Cambiar_con_el_reloj_del_handler_en_el_dia_anterior_al_de_la_base_lo_rechaza_la_base_sin_escribir_nada()
    {
        var id = await ModificacionAsync(-5);
        var version = await VersionAsync(id);
        var onceYMediaUtcDeAnteayer = await OnceYMediaUtcDeAnteayerAsync();

        await using (var contexto = Contexto(_usuario))
        {
            var resultado = await CambiarAsync(contexto, new RelojFijo(onceYMediaUtcDeAnteayer), id, version);
            resultado.Error.Codigo.Should().Be("AjusteRequisitoContrato.DiaCambiado");
        }

        await using var comprobacion = Contexto(_usuario);
        var ajustes = await comprobacion.Set<AjusteRequisitoContrato>().AsNoTracking().Where(a => a.ContratoAccesoId == _contrato).ToListAsync();
        ajustes.Should().ContainSingle(a => a.Id == id).Which.VigenteHasta.Should().BeNull();
        ajustes.Should().ContainSingle("el sustituto no entra si la base rechaza el fin");
    }

    /// <summary>
    /// El residual que declaraba Anular, reproducido a cualquier hora: el handler cuenta un día de Madrid anterior al de la
    /// base, así que un ajuste que empieza hoy según la base empieza mañana según él y su dominio lo deja anular; el disparador,
    /// con su día, lo rechaza. El Command responde <c>AjusteRequisitoContrato.DiaCambiado</c>, no un 500, y no anula nada.
    /// </summary>
    [Fact]
    public async Task Anular_con_el_reloj_del_handler_en_el_dia_anterior_al_de_la_base_responde_dia_cambiado_sin_anular()
    {
        var onceYMediaUtcDeAnteayer = await OnceYMediaUtcDeAnteayerAsync();
        var hoyDelHandler = CaeManager.Domain.Common.DiaDeNegocio.De(onceYMediaUtcDeAnteayer);
        var id = await GuardarAsync(AjusteRequisitoContrato.Modificar(
            _contrato, _requisito, _tipo, SinBloqueo, "Visita puntual", _usuario, hoyDelHandler.AddDays(1), null, hoyDelHandler));
        var version = await VersionAsync(id);

        await using (var contexto = Contexto(_usuario))
        {
            var handler = new CaeManager.Application.Inbound.Requisitos.Commands.AjustesContrato.AnularAjusteRequisitoContratoCommandHandler(
                new AjusteRequisitoContratoRepository(contexto), new ContratoAccesoRepository(contexto), new AlcanceDatosServiceFalso(),
                new CurrentUserServiceFalso(_usuario, Roles.GestorCae, tenantOrigenId: _tce.Id), new TransaccionDeComando(contexto),
                contexto, new RelojFijo(onceYMediaUtcDeAnteayer), new AutorizacionInboundQuePermite());
            var resultado = await handler.Handle(
                new CaeManager.Application.Inbound.Requisitos.Commands.AjustesContrato.AnularAjusteRequisitoContratoCommand(
                    id, "Error de alta", version),
                CancellationToken.None);

            resultado.Error.Codigo.Should().Be("AjusteRequisitoContrato.DiaCambiado");
        }

        await using var comprobacion = Contexto(_usuario);
        (await comprobacion.Set<AjusteRequisitoContrato>().AsNoTracking().SingleAsync(a => a.Id == id))
            .AnuladoEnUtc.Should().BeNull("la base no anula lo que empieza hoy según su día");
    }

    /// <summary>
    /// Las 23:30 UTC de dos días antes del día de la base: ya es el día anterior al de la base en Madrid (UTC+1 o UTC+2). Un
    /// reloj fijo en ese instante cuenta el día anterior aunque la medianoche caiga durante el test.
    /// </summary>
    private async Task<DateTimeOffset> OnceYMediaUtcDeAnteayerAsync()
    {
        DateOnly hoyDeLaBase;
        await using (var lectura = Contexto(_usuario))
            hoyDeLaBase = await lectura.Database.SqlQueryRaw<DateOnly>($"SELECT {HoyEnLaBase} AS \"Value\"").SingleAsync();
        var instante = new DateTimeOffset(hoyDeLaBase.AddDays(-2).ToDateTime(new TimeOnly(23, 30)), TimeSpan.Zero);
        CaeManager.Domain.Common.DiaDeNegocio.De(instante).Should().Be(hoyDeLaBase.AddDays(-1));
        return instante;
    }

    private async Task<Guid> VersionAsync(Guid id)
    {
        await using var lectura = Contexto(_usuario);
        return (await lectura.Set<AjusteRequisitoContrato>().AsNoTracking().SingleAsync(a => a.Id == id)).Version;
    }

    private async Task<CaeManager.Domain.Common.Result<Guid>> CambiarAsync(
        CaeManagerDbContext contexto, TimeProvider reloj, Guid id, Guid version, AtributosInclusionRequisito? atributos = null)
    {
        var handler = new CaeManager.Application.Inbound.Requisitos.Commands.AjustesContrato.CambiarAjusteRequisitoContratoCommandHandler(
            new AjusteRequisitoContratoRepository(contexto), new ContratoAccesoRepository(contexto), contexto, contexto,
            new CaeManager.Infrastructure.Persistence.Repositories.TipoDocumentoRepository(contexto), new AlcanceDatosServiceFalso(),
            new CurrentUserServiceFalso(_usuario, Roles.GestorCae, tenantOrigenId: _tce.Id), new TransaccionDeComando(contexto), contexto,
            reloj, new AutorizacionInboundQuePermite());
        return await handler.Handle(
            new CaeManager.Application.Inbound.Requisitos.Commands.AjustesContrato.CambiarAjusteRequisitoContratoCommand(
                id, atributos is null ? new ValoresModificadosRequisito(null, null, 0, null) : null, atributos, "Sin tolerancia", null, null, version),
            CancellationToken.None);
    }

    /// <summary>
    /// El <c>now()</c> de la transacción del Command, leído por la conexión del contexto: el mismo instante con que el
    /// disparador calcula su día (<c>now()</c> es el inicio de la transacción). Falla si se lee fuera de una transacción, porque
    /// entonces sería otro instante.
    /// </summary>
    private sealed class RelojDeLaTransaccion(CaeManagerDbContext contexto) : TimeProvider
    {
        public DateTimeOffset? Leido { get; private set; }

        public override DateTimeOffset GetUtcNow()
        {
            if (contexto.Database.CurrentTransaction is null)
                throw new InvalidOperationException("El reloj de la transacción se lee dentro de la transacción del Command.");
            var ahora = contexto.Database.SqlQueryRaw<DateTime>("SELECT pg_catalog.now() AS \"Value\"").AsEnumerable().Single();
            Leido = new DateTimeOffset(DateTime.SpecifyKind(ahora, DateTimeKind.Utc));
            return Leido.Value;
        }
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }

    private Task<Guid> ModificacionAsync(int desdeDias, RequisitoPlantilla? requisito = null) =>
        GuardarAsync(AjusteRequisitoContrato.Modificar(
            _contrato, requisito ?? _requisito, requisito == _queSube ? _tipoQueSube : _tipo, SinBloqueo, "Visita puntual", _usuario,
            Hoy.AddDays(desdeDias), null, Hoy));

    private async Task<Guid> GuardarAsync(AjusteRequisitoContrato ajuste)
    {
        await using var contexto = Contexto(_usuario);
        contexto.AjustesRequisitoContrato.Add(ajuste);
        await contexto.SaveChangesAsync();
        return ajuste.Id;
    }

    /// <summary>
    /// Añade bajo el runtime la Actividad al contrato con el inicio dado, fijado a mano: el dominio no admite un inicio pasado
    /// (<c>ActividadContrato.Anadir</c> con primer día, B15b-5 L1) y estos tests ejercen la base, que sí lo admite.
    /// </summary>
    private async Task<Guid> AnadirActividadAsync(ActividadCatalogo actividad, DateOnly? desde)
    {
        await using var contexto = Contexto(_usuario);
        var enContrato = ActividadContrato.Anadir(_contrato, actividad, _usuario);
        contexto.ActividadesContrato.Add(enContrato);
        contexto.Entry(enContrato).Property(a => a.VigenteDesde).CurrentValue = desde;
        await contexto.SaveChangesAsync();
        return enContrato.Id;
    }

    /// <summary>Copia como propietario el ajuste <paramref name="origen"/> con un Id nuevo y <paramref name="asignacion"/>.</summary>
    private async Task<Guid> CopiarAjusteAsync(Guid origen, string asignacion, params (string Nombre, object Valor)[] parametros)
    {
        var id = Guid.NewGuid();
        await ComoPropietarioAsync(
            $"""
            CREATE TEMP TABLE copia AS SELECT * FROM "AjustesRequisitoContrato" WHERE "Id" = @origen;
            UPDATE copia SET "Id" = @nuevo, {asignacion};
            INSERT INTO "AjustesRequisitoContrato" SELECT * FROM copia;
            """, [("origen", origen), ("nuevo", id), .. parametros]);
        return id;
    }

    private async Task<int> ComoPropietarioAsync(string sql, params (string Nombre, object Valor)[] parametros)
    {
        await using var propietario = await PropietarioAsync();
        await using var orden = new NpgsqlCommand(sql, propietario);
        foreach (var (nombre, valor) in parametros)
            orden.Parameters.AddWithValue(nombre, valor);
        return await orden.ExecuteNonQueryAsync();
    }

    /// <summary>La sentencia bajo <c>cae_app_runtime</c> con el contexto firmado del Tenant TCE.</summary>
    private async Task<int> ComoRuntimeAsync(string sql, params (string Nombre, object Valor)[] parametros)
    {
        await using var contexto = Contexto(_usuario);
        return await contexto.Database.ExecuteSqlRawAsync(
            sql, parametros.Select(p => (object)new NpgsqlParameter(p.Nombre, p.Valor)).ToArray());
    }

    private static async Task<PostgresException> FallaAsync(Func<Task> accion)
    {
        try
        {
            await accion();
        }
        catch (PostgresException e)
        {
            return e;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException pg)
        {
            return pg;
        }

        throw new Xunit.Sdk.XunitException("Se esperaba que la base lo rechazara.");
    }

    private async Task<NpgsqlConnection> PropietarioAsync()
    {
        var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        return conexion;
    }

    // Sin usuario: identidad propietaria (siembra). Con usuario: cae_app_runtime con contexto firmado del Tenant TCE.
    private CaeManagerDbContext Contexto(Guid? usuario = null)
    {
        ICurrentUserService? usuarioActual = usuario is { } id ? new CurrentUserServiceFalso(id, Roles.GestorCae, tenantOrigenId: _tce.Id) : null;
        var tenant = new TenantActualAmbiental { TenantId = _tce.Id };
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
