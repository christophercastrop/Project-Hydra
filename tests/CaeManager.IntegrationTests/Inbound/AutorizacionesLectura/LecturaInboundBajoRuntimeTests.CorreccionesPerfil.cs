using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Infrastructure.Exportacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class LecturaInboundBajoRuntimeTests
{
    private readonly PuestoCatalogo _puestoCorreccion = PuestoCatalogo.Nuevo("montaje-prueba", "Montaje");
    private readonly ActividadCatalogo _actividadCorreccion = new("montaje-prueba", "Montaje");
    private readonly RiesgoCatalogo _riesgoCorreccion = RiesgoCatalogo.Nuevo("altura-prueba", "Altura");

    private async Task PrepararCatalogoCorreccionAsync()
    {
        await using var propietario = Contexto(_lector.Id);
        propietario.AddRange(_puestoCorreccion, _actividadCorreccion, _riesgoCorreccion);
        await propietario.SaveChangesAsync();
    }

    private CorreccionPerfilTrabajador CorreccionInicial() =>
        CorreccionPerfilTrabajador.Corregir(_vigente.Id, _contratista.Id, _ana, _puestoCorreccion,
            [_actividadCorreccion.Id], [_riesgoCorreccion.Id], _hoy);

    [Fact]
    public async Task La_correccion_exige_contexto_firmado_y_solo_el_runtime_puede_leer_y_anadir()
    {
        await PrepararCatalogoCorreccionAsync();
        await using var tce = Contexto(_lector.Id, _usuarioLector);
        await InsertarCorreccionAsync(tce, _hoy);
        ExportacionCompletaTenant.TiposExportables(tce.Model).Should()
            .Contain(t => t.ClrType == typeof(CorreccionPerfilTrabajador));

        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena)).Options;
        await using var sinFirma = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(),
            new TenantActualAmbiental { TenantId = _lector.Id });
        (await sinFirma.Database.SqlQueryRaw<bool>("""
            SELECT current_user = 'cae_app_runtime' AND relrowsecurity AND relforcerowsecurity
                AND pg_catalog.row_security_active(oid)
                AND has_table_privilege(oid, 'SELECT') AND has_table_privilege(oid, 'INSERT')
                AND NOT has_any_column_privilege(oid, 'UPDATE, REFERENCES')
                AND NOT has_table_privilege(oid, 'DELETE, TRUNCATE, TRIGGER, MAINTAIN') AS "Value"
            FROM pg_catalog.pg_class WHERE oid = 'public."CorreccionesPerfilTrabajador"'::regclass
            """).SingleAsync()).Should().BeTrue();
        (await sinFirma.CorreccionesPerfilTrabajador.AnyAsync(c => c.ContratoAccesoId == _vigente.Id)).Should().BeFalse();
        (await ErrorCorreccionAsync(() => InsertarCorreccionAsync(sinFirma, _hoy.AddDays(1), 2)))
            .SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        foreach (var rol in new[] { "cae_app_soporte", "cae_app_aprovisionamiento" })
        {
            (await tce.Database.SqlQuery<bool>($"""
                SELECT has_any_column_privilege({rol}::name, oid, 'SELECT, INSERT, UPDATE, REFERENCES')
                    OR has_table_privilege({rol}::name, oid, 'DELETE, TRUNCATE, TRIGGER, MAINTAIN') AS "Value"
                FROM pg_catalog.pg_class WHERE oid = 'public."CorreccionesPerfilTrabajador"'::regclass
                """).SingleAsync()).Should().BeFalse();
        }
    }

    [Fact]
    public async Task La_correccion_solo_es_del_Tenant_TCE_y_la_ultima_revision_de_manana_no_cambia_hoy()
    {
        await PrepararCatalogoCorreccionAsync();
        await using var tce = Contexto(_lector.Id, _usuarioLector, actorAuditoria: new ActorCorreccion(ActorAuditoria.Normal(_usuarioLector)));
        (await tce.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
        var repositorio = new CorreccionPerfilTrabajadorRepository(tce);
        var inicial = CorreccionInicial();
        repositorio.Agregar(inicial);
        await tce.SaveChangesAsync();
        var cambio = inicial.Cambiar(_puestoCorreccion, [], [], _hoy);
        repositorio.Agregar(cambio);
        await tce.SaveChangesAsync();
        var ultima = cambio.Cambiar(_puestoCorreccion, [], [_riesgoCorreccion.Id], _hoy);
        repositorio.Agregar(ultima);
        await tce.SaveChangesAsync();

        Task<CorreccionPerfilTrabajador?> En(DateOnly dia) =>
            repositorio.ObtenerVigenteAsync(_vigente.Id, _contratista.Id, _ana, dia, default);

        (await En(_hoy.AddDays(-1))).Should().BeNull();
        (await En(_hoy))!.Id.Should().Be(inicial.Id);
        (await En(_hoy.AddDays(1)))!.Id.Should().Be(ultima.Id);
        (await repositorio.ObtenerUltimaAsync(_vigente.Id, _contratista.Id, _ana, default))!.Id.Should().Be(ultima.Id);
        (await repositorio.ObtenerUltimaAsync(_sinAutorizacion.Id, _contratista.Id, _ana, default)).Should().BeNull();
        (await repositorio.ObtenerUltimaAsync(_vigente.Id, _otroLector.Id, _ana, default)).Should().BeNull();
        (await repositorio.ObtenerUltimaAsync(_vigente.Id, _contratista.Id, _eva, default)).Should().BeNull();

        var registro = await tce.RegistrosAuditoria.SingleAsync(r => r.EntidadId == inicial.Id);
        registro.ActorRealUsuarioId.Should().Be(_usuarioLector);
        using var datos = JsonDocument.Parse(registro.DatosDespues!);
        foreach (var propiedad in new[] { "TrabajadorOrigenId", "PuestoId", "ActividadIds", "RiesgoIds" })
            datos.RootElement.GetProperty(propiedad).GetString().Should().Be("***");
        datos.RootElement.TryGetProperty("CodigoConvenio", out _).Should().BeFalse();

        // Sin el filtro de EF: es la RLS la que oculta las tres revisiones al Tenant TEC y al otro Tenant TCE.
        async Task<int> Visibles(CaeManagerDbContext contexto) =>
            await contexto.Database.SqlQuery<int>($"""
                SELECT count(*)::integer AS "Value" FROM public."CorreccionesPerfilTrabajador"
                WHERE "ContratoAccesoId" = {_vigente.Id} AND "TrabajadorOrigenId" = {_ana}
                """).SingleAsync();

        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        await using var otro = Contexto(_otroLector.Id, _usuarioOtroLector);
        (await Visibles(tce)).Should().Be(3);
        (await Visibles(tec)).Should().Be(0);
        (await Visibles(otro)).Should().Be(0);
        (await ErrorCorreccionAsync(() => InsertarCorreccionAsync(otro, _hoy))).SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task La_base_exige_asignacion_confirmada_del_mismo_contrato_Tenant_TEC_y_Trabajador_vigente()
    {
        await PrepararCatalogoCorreccionAsync();
        await using var tce = Contexto(_lector.Id, _usuarioLector);
        // El disparador controla la asignación antes de que PostgreSQL compruebe la FK local.
        (await tce.Database.SqlQueryRaw<string>("""
            SELECT pg_catalog.pg_get_constraintdef(oid) AS "Value" FROM pg_catalog.pg_constraint
            WHERE conrelid = 'public."CorreccionesPerfilTrabajador"'::regclass
              AND conname = 'FK_CorreccionesPerfilTrabajador_Contrato'
            """).SingleAsync()).Should().Contain("FOREIGN KEY (\"TenantId\", \"ContratoAccesoId\")")
            .And.Contain("\"ContratosAcceso\"(\"TenantId\", \"Id\") ON DELETE CASCADE");
        foreach (var intento in new Func<Task>[]
                 {
                     () => InsertarCorreccionAsync(tce, _hoy, contrato: _deOtroLector.Id),
                     () => InsertarCorreccionAsync(tce, _hoy, contrato: _otroDestinatario.Id),
                     () => InsertarCorreccionAsync(tce, _hoy, tec: _otroLector.Id),
                     () => InsertarCorreccionAsync(tce, _hoy, trabajador: _eva),
                     () => InsertarCorreccionAsync(tce, _hoy, trabajador: _iker),
                 })
        {
            var error = await ErrorCorreccionAsync(intento);
            error.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
            error.ConstraintName.Should().Be("TR_CorreccionesPerfilTrabajador_Asignacion");
        }
        (await ErrorCorreccionAsync(() => InsertarCorreccionAsync(tce, _hoy, puesto: Guid.NewGuid())))
            .ConstraintName.Should().Be("FK_CorreccionesPerfilTrabajador_CatalogoPuestos_PuestoId");
        (await ErrorCorreccionAsync(() => InsertarCorreccionAsync(tce, _hoy, riesgos: [_actividadCorreccion.Id])))
            .ConstraintName.Should().Be("TR_CorreccionesPerfilTrabajador_Catalogo");
        await InsertarCorreccionAsync(tce, _hoy);
    }

    [Fact]
    public async Task Ni_el_SQL_directo_reescribe_revisiones_ni_acepta_fechas_o_saltos_de_revision()
    {
        await PrepararCatalogoCorreccionAsync();
        await using var tce = Contexto(_lector.Id, _usuarioLector);
        async Task Rechaza(DateOnly fecha, int revision)
        {
            var error = await ErrorCorreccionAsync(() => InsertarCorreccionAsync(tce, fecha, revision));
            error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
            error.ConstraintName.Should().Be("TR_CorreccionesPerfilTrabajador_Vigencia");
        }

        await Rechaza(_hoy.AddDays(-1), 1);
        await Rechaza(_hoy.AddDays(1), 1);
        await InsertarCorreccionAsync(tce, _hoy);
        await Rechaza(_hoy, 2);
        await Rechaza(_hoy.AddDays(2), 2);
        await Rechaza(_hoy.AddDays(1), 3);
        await InsertarCorreccionAsync(tce, _hoy.AddDays(1), 2);
        await Rechaza(_hoy.AddDays(1), 2);

        Task Modificar(CaeManagerDbContext contexto) => contexto.Database.ExecuteSqlAsync($"""
            UPDATE public."CorreccionesPerfilTrabajador" SET "Revision" = 8 WHERE "ContratoAccesoId" = {_vigente.Id}
            """);
        (await ErrorCorreccionAsync(() => Modificar(tce))).SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        (await ErrorCorreccionAsync(() => tce.Database.ExecuteSqlAsync($"""
            DELETE FROM public."CorreccionesPerfilTrabajador" WHERE "ContratoAccesoId" = {_vigente.Id}
            """))).SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        await using var propietario = Contexto(_lector.Id);
        (await ErrorCorreccionAsync(() => Modificar(propietario))).ConstraintName.Should().Be("TR_CorreccionesPerfilTrabajador_Inmutable");
        (await tce.CorreccionesPerfilTrabajador.Where(c => c.ContratoAccesoId == _vigente.Id)
            .OrderBy(c => c.Revision).Select(c => c.Revision).ToListAsync()).Should().Equal(1, 2);
    }

    [Fact]
    public async Task Dos_correcciones_concurrentes_de_la_misma_revision_compiten_por_el_indice_unico()
    {
        await PrepararCatalogoCorreccionAsync();
        await using var primera = Contexto(_lector.Id, _usuarioLector);
        await using var segunda = Contexto(_lector.Id, _usuarioLector);
        await using var transaccionPrimera = await primera.Database.BeginTransactionAsync();
        await InsertarCorreccionAsync(primera, _hoy);

        await using var transaccionSegunda = await segunda.Database.BeginTransactionAsync();
        var pid = ((NpgsqlConnection)segunda.Database.GetDbConnection()).ProcessID;
        var competidora = InsertarCorreccionAsync(segunda, _hoy);

        // Si la primera confirma antes de que la segunda llegue al índice, la rechaza el disparador de vigencia.
        var bloqueada = false;
        using var plazo = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!bloqueada && !competidora.IsCompleted && !plazo.IsCancellationRequested)
        {
            bloqueada = await primera.Database.SqlQuery<bool>(
                $"""SELECT pg_backend_pid() = ANY(pg_blocking_pids({pid})) AS "Value" """).SingleAsync();
        }
        await transaccionPrimera.CommitAsync();

        var error = await ErrorCorreccionAsync(() => competidora);
        error.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        error.ConstraintName.Should().Be("UX_CorreccionesPerfilTrabajador_Revision");
        bloqueada.Should().BeTrue();
    }

    [Fact]
    public void El_CHECK_de_referencia_segun_tipo_de_plantilla_coincide_con_la_migracion()
    {
        const string nombre = "CK_PlantillasRequisitos_UnaReferenciaSegunTipo";
        using var contexto = Contexto(_lector.Id);
        var modelo = contexto.GetService<IDesignTimeModel>().Model;
        var check = modelo.FindEntityType(typeof(PlantillaRequisitos))!.GetCheckConstraints()
            .Should().ContainSingle(c => c.ModelName == nombre).Subject;
        var migracion = new AnadeCorreccionesPerfilTrabajador().UpOperations.OfType<AddCheckConstraintOperation>()
            .Should().ContainSingle(c => c.Table == "PlantillasRequisitos" && c.Name == nombre).Subject;

        check.Sql.Should().Be(migracion.Sql);
    }

    [Fact]
    public async Task Una_plantilla_activa_por_puesto_y_Tenant_y_el_Down_no_descarta_ni_una_retirada()
    {
        await PrepararCatalogoCorreccionAsync();
        await using var tce = Contexto(_lector.Id, _usuarioLector);
        var plantilla = PlantillaRequisitos.ParaPuesto(_puestoCorreccion);
        var repositorio = new PlantillaRequisitosRepository(tce);
        repositorio.Agregar(plantilla);
        await tce.SaveChangesAsync();
        (await repositorio.ExisteActivaAsync(TipoPlantillaRequisitos.PorPuesto, _puestoCorreccion.Id)).Should().BeTrue();
        await using (var duplicado = Contexto(_lector.Id, _usuarioLector))
        {
            duplicado.PlantillasRequisitos.Add(PlantillaRequisitos.ParaPuesto(_puestoCorreccion));
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => duplicado.SaveChangesAsync());
            error.InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        }
        (await ErrorCorreccionAsync(() => tce.Database.ExecuteSqlAsync($"""
            UPDATE public."PlantillasRequisitos" SET "ActividadId" = {_actividadCorreccion.Id} WHERE "Id" = {plantilla.Id}
            """))).ConstraintName.Should().Be("CK_PlantillasRequisitos_UnaReferenciaSegunTipo");
        plantilla.Retirar();
        await tce.SaveChangesAsync();
        var fallo = await ErrorCorreccionAsync(() => MigrarCorreccionesAsync(new AnadeCorreccionesPerfilTrabajador().DownOperations));
        fallo.ConstraintName.Should().Be("CK_PlantillasRequisitos_Tipo");
        (await tce.PlantillasRequisitos.AsNoTracking().SingleAsync(p => p.Id == plantilla.Id)).PuestoId.Should().Be(_puestoCorreccion.Id);
        (await repositorio.ExisteActivaAsync(TipoPlantillaRequisitos.PorPuesto, _puestoCorreccion.Id)).Should().BeFalse();
        repositorio.Agregar(PlantillaRequisitos.ParaPuesto(_puestoCorreccion));
        await tce.SaveChangesAsync();
    }

    [Fact]
    public async Task Down_y_Up_en_vacio_y_rechazo_del_Down_con_una_correccion_de_otro_Tenant()
    {
        var migracion = new AnadeCorreccionesPerfilTrabajador();
        await MigrarCorreccionesAsync(migracion.DownOperations);
        await MigrarCorreccionesAsync(migracion.UpOperations);
        await PrepararCatalogoCorreccionAsync();
        await using var tce = Contexto(_lector.Id, _usuarioLector);
        await InsertarCorreccionAsync(tce, _hoy);
        var error = await ErrorCorreccionAsync(() => MigrarCorreccionesAsync(migracion.DownOperations));
        error.SqlState.Should().Be(PostgresErrorCodes.RaiseException);
        (await tce.CorreccionesPerfilTrabajador.AnyAsync(c => c.ContratoAccesoId == _vigente.Id)).Should().BeTrue();
    }

    private Task InsertarCorreccionAsync(CaeManagerDbContext contexto, DateOnly fecha, int revision = 1,
        Guid? contrato = null, Guid? tec = null, Guid? trabajador = null, Guid? puesto = null, Guid[]? riesgos = null) =>
        contexto.Database.ExecuteSqlAsync($"""
            INSERT INTO public."CorreccionesPerfilTrabajador"
                ("Id", "TenantId", "ContratoAccesoId", "TenantOrigenId", "TrabajadorOrigenId", "Revision",
                 "VigenteDesde", "PuestoId", "ActividadIds", "RiesgoIds")
            VALUES ({IdentificadorEntidad.Nuevo()}, {_lector.Id}, {contrato ?? _vigente.Id}, {tec ?? _contratista.Id}, {trabajador ?? _ana},
                    {revision}, {fecha}, {puesto ?? _puestoCorreccion.Id}, ARRAY[]::uuid[], {riesgos ?? Array.Empty<Guid>()})
            """);

    private static Task<PostgresException> ErrorCorreccionAsync(Func<Task> actuar) =>
        Assert.ThrowsAsync<PostgresException>(actuar);

    private async Task MigrarCorreccionesAsync(IReadOnlyList<MigrationOperation> operaciones)
    {
        await using var propietario = Contexto(_otroLector.Id);
        var comandos = propietario.GetService<IMigrationsSqlGenerator>().Generate(operaciones);
        comandos.Should().OnlyContain(c => !c.TransactionSuppressed);
        await using var transaccion = await propietario.Database.BeginTransactionAsync();
        foreach (var comando in comandos)
            await propietario.Database.ExecuteSqlRawAsync(comando.CommandText);
        await transaccion.CommitAsync();
    }

    private sealed class ActorCorreccion(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }
}
