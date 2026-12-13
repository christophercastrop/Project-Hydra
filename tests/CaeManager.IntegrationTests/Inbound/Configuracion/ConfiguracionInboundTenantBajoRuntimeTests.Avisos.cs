using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Exportacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Configuracion;

public partial class ConfiguracionInboundTenantBajoRuntimeTests
{
    private static readonly DateOnly Dia = new(2026, 12, 14);

    private static async Task<(ReglaAvisoTenantInbound Regla, GrupoDestinoAvisoInbound Grupo)> PrepararAsync(
        CaeManagerDbContext contexto, bool resumen = false)
    {
        var regla = resumen
            ? ReglaAvisoTenantInbound.DeSerieIniciales(Dia).Single(r => r.DiaResumen != null)
            : ReglaAvisoTenantInbound.Propia("Carga", PautaAvisoInbound.DocumentoNuevo(), Dia);
        var grupo = new GrupoDestinoAvisoInbound();
        var repositorio = new AvisosInboundRepository(contexto);
        repositorio.Agregar(regla);
        repositorio.Agregar(grupo);
        await contexto.SaveChangesAsync();
        return (regla, grupo);
    }

    [Fact]
    public async Task La_RLS_forzada_aisla_reglas_grupos_y_avisos_incluso_sin_filtros_de_EF_y_sin_firma()
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var (regla, grupo) = await PrepararAsync(x);
        var aviso = AvisoProgramadoInbound.Programar(grupo.Id, regla, Guid.NewGuid(), Dia);
        x.Add(aviso);
        await x.SaveChangesAsync();

        await using var y = Contexto(_tceY.Id, _usuarioY);
        var (otra, destino) = await PrepararAsync(y);
        y.Add(AvisoProgramadoInbound.Programar(destino.Id, otra, aviso.HechoId, Dia));
        await y.SaveChangesAsync();
        (await y.ReglasAvisoInbound.IgnoreQueryFilters().Select(r => r.Id).ToListAsync()).Should().Equal(otra.Id);
        (await y.GruposDestinoAvisoInbound.IgnoreQueryFilters().Select(g => g.Id).ToListAsync()).Should().Equal(destino.Id);
        (await y.AvisosProgramados.IgnoreQueryFilters().Select(a => a.ReglaId).ToListAsync()).Should().Equal(otra.Id);
        (await x.AvisosProgramados.IgnoreQueryFilters().Select(a => a.Id).ToListAsync()).Should().Equal(aviso.Id);
        (await y.Database.ExecuteSqlAsync($"""
            UPDATE "AvisosProgramados" SET "Estado" = 'EnCurso', "Intentos" = 1 WHERE "Id" = {aviso.Id}
            """)).Should().Be(0);
        var cruce = await Assert.ThrowsAsync<PostgresException>(() => y.Database.ExecuteSqlAsync($"""
            INSERT INTO "GruposDestinoAvisoInbound" ("Id", "TenantId") VALUES ({IdentificadorEntidad.Nuevo()}, {_tceX.Id})
            """));
        cruce.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);

        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena)).Options;
        await using var sinFirma = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(),
            new TenantActualAmbiental { TenantId = _tceX.Id });
        (await sinFirma.ReglasAvisoInbound.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        (await sinFirma.GruposDestinoAvisoInbound.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        (await sinFirma.AvisosProgramados.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        foreach (var tabla in new[] { "ReglasAvisoInbound", "GruposDestinoAvisoInbound", "AvisosProgramados" })
        {
            (await sinFirma.Database.SqlQuery<bool>($"""
                SELECT current_user = 'cae_app_runtime' AND relrowsecurity AND relforcerowsecurity
                    AND pg_catalog.row_security_active(oid) AND has_table_privilege(oid, 'SELECT')
                    AND has_table_privilege(oid, 'INSERT') AND NOT has_column_privilege(oid, 'TenantId', 'UPDATE')
                    AND NOT has_column_privilege(oid, 'Id', 'UPDATE') AND NOT has_any_column_privilege(oid, 'REFERENCES')
                    AND NOT has_table_privilege(oid, 'DELETE, TRUNCATE, TRIGGER, MAINTAIN') AS "Value"
                FROM pg_catalog.pg_class WHERE relnamespace = 'public'::regnamespace AND relname = {tabla}
                """).SingleAsync()).Should().BeTrue(tabla);
            foreach (var rol in new[] { "cae_app_soporte", "cae_app_aprovisionamiento" })
            {
                (await x.Database.SqlQuery<bool>($"""
                    SELECT has_any_column_privilege({rol}::name, oid, 'SELECT, INSERT, UPDATE, REFERENCES')
                        OR has_table_privilege({rol}::name, oid, 'DELETE, TRUNCATE, TRIGGER, MAINTAIN') AS "Value"
                    FROM pg_catalog.pg_class WHERE relnamespace = 'public'::regnamespace AND relname = {tabla}
                    """).SingleAsync()).Should().BeFalse(rol);
            }
        }
    }

    [Theory]
    [InlineData(true, "FK_AvisosProgramados_Regla")]
    [InlineData(false, "FK_AvisosProgramados_Grupo")]
    public async Task Un_aviso_no_admite_la_regla_ni_el_grupo_de_otro_Tenant(bool cruzarRegla, string restriccion)
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        await using var y = Contexto(_tceY.Id, _usuarioY);
        var (reglaX, grupoX) = await PrepararAsync(x);
        var (reglaY, grupoY) = await PrepararAsync(y);
        x.Add(AvisoProgramadoInbound.Programar(cruzarRegla ? grupoX.Id : grupoY.Id,
            cruzarRegla ? reglaY : reglaX, Guid.NewGuid(), Dia));
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => x.SaveChangesAsync());
        var pg = Assert.IsType<PostgresException>(error.InnerException);
        pg.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
        pg.ConstraintName.Should().Be(restriccion);
    }

    [Fact]
    public async Task Las_pautas_se_reconstruyen_y_una_edicion_obsoleta_no_revierte_la_pausa()
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var reglas = ReglaAvisoTenantInbound.DeSerieIniciales(Dia);
        x.ReglasAvisoInbound.AddRange(reglas);
        var propia = ReglaAvisoTenantInbound.Propia("Estados", PautaAvisoInbound.PorEstado(2,
            EstadoParaAvisoInbound.EnTolerancia, EstadoParaAvisoInbound.PendienteDeSubir), Dia);
        x.Add(propia);
        await x.SaveChangesAsync();
        await using var concurrente = Contexto(_tceX.Id, _usuarioX);
        var leidas = await concurrente.ReglasAvisoInbound.ToListAsync();
        foreach (var original in reglas.Append(propia))
        {
            var leida = leidas.Single(r => r.Id == original.Id);
            leida.ParaMotor().Should().BeEquivalentTo(original.ParaMotor());
        }

        var ola = reglas.Single(r => r.DiasUmbral == 30);
        ola.Editar(ola.Nombre, PautaAvisoInbound.Vencimiento(10, 3), Dia.AddDays(1));
        ola.CambiarEstado(false, Dia.AddDays(1));
        await x.SaveChangesAsync();
        leidas.Single(r => r.Id == ola.Id).Editar(ola.Nombre, PautaAvisoInbound.Vencimiento(12), Dia);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => concurrente.SaveChangesAsync());
        await using var lectura = Contexto(_tceX.Id, _usuarioX);
        var guardada = (await new AvisosInboundRepository(lectura).ObtenerReglaAsync(ola.Id))!;
        guardada.Activa.Should().BeFalse();
        guardada.ActivaDesde.Should().Be(Dia.AddDays(1));
        guardada.ParaMotor().Pauta.DiasUmbral.Should().Be(10);
        guardada.CambiarEstado(true, Dia.AddDays(3));
        await lectura.SaveChangesAsync();
        (await new AvisosInboundRepository(x).ObtenerReglaAsync(ola.Id))!.ActivaDesde.Should().Be(Dia.AddDays(3));
    }

    [Fact]
    public async Task La_base_impide_disfrazar_retirar_o_borrar_una_regla_de_serie_y_rechaza_pautas_invalidas()
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var regla = ReglaAvisoTenantInbound.DeSerieIniciales(Dia).Single(r => r.DiasUmbral == 30);
        x.Add(regla);
        await x.SaveChangesAsync();
        foreach (var cambio in new[]
                 {
                     "\"Nombre\" = 'Vencimiento a 7 días'", "\"Disparador\" = 'DocumentoNuevo', \"DiasUmbral\" = 0",
                     "\"Retirada\" = true, \"Activa\" = false", "\"DiasUmbral\" = 91", "\"RepetirCadaDias\" = -1",
                     "\"Estados\" = ARRAY[2]", "\"DiaResumen\" = 1",
                 })
        {
            var orden = $"UPDATE \"ReglasAvisoInbound\" SET {cambio}, \"Revision\" = 2 WHERE \"Id\" = {{0}}";
            var error = await Assert.ThrowsAsync<PostgresException>(() => x.Database.ExecuteSqlRawAsync(orden, regla.Id));
            error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation, cambio);
        }
        foreach (var orden in new[] { "DELETE FROM \"ReglasAvisoInbound\"", "UPDATE \"ReglasAvisoInbound\" SET \"DeSerie\" = false" })
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => x.Database.ExecuteSqlRawAsync(orden));
            error.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        }
    }

    [Fact]
    public async Task La_pausa_y_la_reanudacion_impiden_reservar_un_aviso_de_la_vigencia_anterior()
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var (regla, grupo) = await PrepararAsync(x);
        var aviso = AvisoProgramadoInbound.Programar(grupo.Id, regla, Guid.NewGuid(), Dia);
        x.Add(aviso);
        await x.SaveChangesAsync();
        foreach (var activa in new[] { false, true })
        {
            regla.CambiarEstado(activa, Dia.AddDays(1));
            await x.SaveChangesAsync();
            var error = await Assert.ThrowsAsync<PostgresException>(() => x.Database.ExecuteSqlAsync($"""
                UPDATE "AvisosProgramados" SET "Estado" = 'EnCurso', "Intentos" = 1 WHERE "Id" = {aviso.Id}
                """));
            error.ConstraintName.Should().Be("TR_AvisosProgramados_Regla");
        }
        var nuevo = AvisoProgramadoInbound.Programar(grupo.Id, regla, aviso.HechoId, Dia.AddDays(1));
        x.Add(nuevo);
        await x.SaveChangesAsync();
        nuevo.Reservar();
        await x.SaveChangesAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dos_programaciones_concurrentes_y_un_reintento_conservan_una_sola_entrega_por_grupo(bool resumen)
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var (regla, grupo) = await PrepararAsync(x, resumen);
        Guid? hecho = resumen ? null : Guid.NewGuid();
        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        using var tenant = AmbitoTenantExplicito.Establecer(_tceX.Id);
        await using var primero = Contexto(_tceX.Id, sistema: true);
        await using var segundo = Contexto(_tceX.Id, sistema: true);
        foreach (var contexto in new[] { primero, segundo })
        {
            (await contexto.Database.SqlQueryRaw<bool>("""
                SELECT current_user = 'cae_app_runtime' AND public.app_ctx_valido()
                    AND public.app_ctx_usuario_id() IS NULL AS "Value"
                """).SingleAsync()).Should().BeTrue();
            contexto.Add(AvisoProgramadoInbound.Programar(grupo.Id, regla, hecho, Dia));
        }

        var resultados = await Task.WhenAll(GuardarAsync(primero), GuardarAsync(segundo));
        resultados.Should().BeEquivalentTo(new[] { "alta", "duplicado" });

        await using var a = Contexto(_tceX.Id, sistema: true);
        await using var b = Contexto(_tceX.Id, sistema: true);
        var aviso = (await new AvisosInboundRepository(a).ObtenerAvisoAsync(grupo.Id, regla.Id, hecho, Dia))!;
        var obsoleto = (await new AvisosInboundRepository(b).ObtenerAvisoAsync(grupo.Id, regla.Id, hecho, Dia))!;
        aviso.Reservar();
        await a.SaveChangesAsync();
        aviso.LiberarTrasFallo();
        await a.SaveChangesAsync();
        obsoleto.Reservar();
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => b.SaveChangesAsync());
        aviso.Reservar();
        await a.SaveChangesAsync();
        aviso.ConfirmarEntrega(DateTime.UtcNow);
        await a.SaveChangesAsync();

        var reabrir = await Assert.ThrowsAsync<PostgresException>(() => a.Database.ExecuteSqlAsync($"""
            UPDATE "AvisosProgramados" SET "Estado" = 'Pendiente', "EntregadoEnUtc" = NULL WHERE "Id" = {aviso.Id}
            """));
        reabrir.ConstraintName.Should().Be("TR_AvisosProgramados_Entrega");
        var otro = new GrupoDestinoAvisoInbound();
        a.Add(otro);
        await a.SaveChangesAsync();
        a.Add(AvisoProgramadoInbound.Programar(otro.Id, regla, hecho, Dia));
        a.Add(AvisoProgramadoInbound.Programar(grupo.Id, regla, hecho, Dia.AddDays(7)));
        if (!resumen)
            a.Add(AvisoProgramadoInbound.Programar(grupo.Id, regla, Guid.NewGuid(), Dia));
        await a.SaveChangesAsync();
        var entrega = await b.AvisosProgramados.AsNoTracking()
            .SingleAsync(p => p.GrupoDestinoId == grupo.Id && p.DiaPrevisto == Dia && p.HechoId == hecho);
        entrega.Id.Should().Be(aviso.Id);
        entrega.Intentos.Should().Be(2);
        entrega.Estado.Should().Be(EstadoEntregaAvisoInbound.Entregado);
        entrega.EntregadoEnUtc.Should().NotBeNull();

        static async Task<string> GuardarAsync(CaeManagerDbContext contexto)
        {
            try
            {
                await contexto.SaveChangesAsync();
                return "alta";
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException
                { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "UX_AvisosProgramados_Ocurrencia" })
            {
                return "duplicado";
            }
        }
    }

    [Fact]
    public async Task La_exportacion_incluye_las_tres_tablas_y_la_auditoria_oculta_nombre_grupo_y_hecho()
    {
        await using var x = Contexto(_tceX.Id, _usuarioX, actor: new ActorAvisos(ActorAuditoria.Normal(_usuarioX)));
        var (regla, grupo) = await PrepararAsync(x);
        var exportables = ExportacionCompletaTenant.TiposExportables(x.Model).Select(t => t.ClrType).ToList();
        exportables.Should().Contain(new[] { typeof(ReglaAvisoTenantInbound), typeof(GrupoDestinoAvisoInbound), typeof(AvisoProgramadoInbound) });
        var alta = await x.RegistrosAuditoria.SingleAsync(r => r.EntidadId == regla.Id);
        alta.ActorRealUsuarioId.Should().Be(_usuarioX);
        using var datos = JsonDocument.Parse(alta.DatosDespues!);
        datos.RootElement.GetProperty("Nombre").GetString().Should().Be("***");

        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        using var tenant = AmbitoTenantExplicito.Establecer(_tceX.Id);
        await using var tarea = Contexto(_tceX.Id, sistema: true, actor: new ActorAvisos(ActorAuditoria.Normal(null)));
        var aviso = AvisoProgramadoInbound.Programar(grupo.Id, regla, Guid.NewGuid(), Dia);
        new AvisosInboundRepository(tarea).Agregar(aviso);
        await tarea.SaveChangesAsync();
        var registro = await tarea.RegistrosAuditoria.SingleAsync(r => r.EntidadId == aviso.Id);
        registro.TipoActor.Should().Be(CaeManager.Domain.Auditoria.TipoActorAuditoria.Sistema);
        using var campos = JsonDocument.Parse(registro.DatosDespues!);
        foreach (var campo in new[] { "GrupoDestinoId", "HechoId" })
            campos.RootElement.GetProperty(campo).GetString().Should().Be("***");
    }

    [Fact]
    public async Task La_retirada_de_un_Tenant_de_demostracion_conserva_los_avisos_del_otro()
    {
        var demo = new Tenant(RetiradaTenantDemoService.NombresTenantsDeDemo[0]);
        var usuario = IdentificadorEntidad.Nuevo();
        await using (var propietario = Contexto(demo.Id))
        {
            propietario.Tenants.Add(demo);
            var rol = await propietario.Roles.SingleAsync(r => r.Name == Roles.Administrador);
            Cuenta(propietario, usuario, demo.Id, rol.Id);
            await propietario.SaveChangesAsync();
        }
        foreach (var (id, cuenta) in new[] { (demo.Id, usuario), (_tceY.Id, _usuarioY) })
        {
            await using var contexto = Contexto(id, cuenta);
            var (regla, grupo) = await PrepararAsync(contexto);
            contexto.Add(AvisoProgramadoInbound.Programar(grupo.Id, regla, Guid.NewGuid(), Dia));
            await contexto.SaveChangesAsync();
        }
        await using (var runtime = Contexto(demo.Id, usuario))
        await using (var propietario = Contexto(demo.Id))
        {
            var validado = await RetiradaTenantDemoService.ValidarTenantRetirableAsync(runtime, demo.Id);
            await RetiradaTenantDemoService.RetirarAsync(propietario, validado, NullLogger.Instance);
        }
        await using var control = Contexto(_tceY.Id);
        foreach (var id in new[] { demo.Id, _tceY.Id })
        {
            (await control.ReglasAvisoInbound.IgnoreQueryFilters().AnyAsync(r => r.TenantId == id)).Should().Be(id == _tceY.Id);
            (await control.GruposDestinoAvisoInbound.IgnoreQueryFilters().AnyAsync(g => g.TenantId == id)).Should().Be(id == _tceY.Id);
            (await control.AvisosProgramados.IgnoreQueryFilters().AnyAsync(a => a.TenantId == id)).Should().Be(id == _tceY.Id);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Down_y_Up_en_vacio_y_rechazo_del_Down_con_una_regla_o_grupo_ajeno(bool soloGrupo)
    {
        var migracion = new AnadeAvisosProgramadosInbound();
        await MigrarAsync(migracion.DownOperations);
        await MigrarAsync(migracion.UpOperations);
        await using var x = Contexto(_tceX.Id, _usuarioX);
        if (soloGrupo)
            x.Add(new GrupoDestinoAvisoInbound());
        else
            x.Add(ReglaAvisoTenantInbound.Propia("Carga", PautaAvisoInbound.DocumentoNuevo(), Dia));
        await x.SaveChangesAsync();
        var error = await Assert.ThrowsAsync<PostgresException>(() => MigrarAsync(migracion.DownOperations));
        error.SqlState.Should().Be(PostgresErrorCodes.RaiseException);
        (await x.GruposDestinoAvisoInbound.AnyAsync()).Should().Be(soloGrupo);
        (await x.ReglasAvisoInbound.AnyAsync()).Should().Be(!soloGrupo);
        (await x.Database.SqlQueryRaw<bool>("""
            SELECT bool_and(relforcerowsecurity) AS "Value" FROM pg_catalog.pg_class WHERE oid IN
            ('public."ReglasAvisoInbound"'::regclass, 'public."GruposDestinoAvisoInbound"'::regclass, 'public."AvisosProgramados"'::regclass)
            """).SingleAsync()).Should().BeTrue();
    }

    private async Task MigrarAsync(IReadOnlyList<MigrationOperation> operaciones)
    {
        await using var propietario = Contexto(_tceY.Id);
        var comandos = propietario.GetService<IMigrationsSqlGenerator>().Generate(operaciones);
        comandos.Should().OnlyContain(c => !c.TransactionSuppressed);
        await using var transaccion = await propietario.Database.BeginTransactionAsync();
        foreach (var comando in comandos)
            await propietario.Database.ExecuteSqlRawAsync(comando.CommandText);
        await transaccion.CommitAsync();
    }

    private sealed class ActorAvisos(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }
}
