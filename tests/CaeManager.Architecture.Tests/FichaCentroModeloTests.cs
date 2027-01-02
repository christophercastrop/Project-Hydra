using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Architecture.Tests.Soporte;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Infrastructure.Auditing;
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

namespace CaeManager.Architecture.Tests;

public class FichaCentroModeloTests
{
    [Fact]
    public void La_via_se_crea_una_vez_y_se_conserva_en_cada_modelo_de_destino_de_8B()
    {
        Migration[] turnos = [
            new ViaDeAltaCentro(), new AcotaPeriodoEnContratoGeneral(), new RectificaEntradaInbound(),
            new ConservaFinPorCierre(), new DistingueAmbitoOriginalInbound(), new PreparaCertificadoPosteriorInbound(),
        ];
        foreach (var turno in turnos)
        {
            var centro = turno.TargetModel.FindEntityType(typeof(Centro).FullName!)!;
            var via = centro.FindProperty(nameof(Centro.ViaAlta));
            via.Should().NotBeNull(turno.GetType().Name);
            via!.ClrType.Should().Be(typeof(int?));
            via.IsNullable.Should().BeTrue();
            via[RelationalAnnotationNames.ColumnType].Should().Be("integer");
        }

        var operaciones = turnos.SelectMany(t => t.UpOperations).ToList();
        operaciones.OfType<AddColumnOperation>().Should().ContainSingle(o => o.Table == "Centros" && o.Name == "ViaAlta");
        operaciones.OfType<DropColumnOperation>().Should().NotContain(o => o.Table == "Centros" && o.Name == "ViaAlta");
    }

    [Fact]
    public void La_guarda_y_el_bloqueo_de_Centros_preceden_al_Drop_en_la_misma_transaccion()
    {
        var operaciones = new ViaDeAltaCentro().DownOperations;
        var guarda = operaciones.First().Should().BeOfType<SqlOperation>().Subject;
        guarda.SuppressTransaction.Should().BeFalse();
        guarda.Sql.Should().MatchRegex(
            """(?s)current_user.*rolbypassrls.*LOCK TABLE public\."Centros" IN ACCESS EXCLUSIVE MODE.*"ViaAlta" IS NOT NULL.*RAISE EXCEPTION""");
        var baja = operaciones.Last().Should().BeOfType<DropColumnOperation>().Subject;
        baja.Table.Should().Be("Centros");
        baja.Name.Should().Be("ViaAlta");
    }

    [Fact]
    public void El_ultimo_modelo_de_destino_coincide_con_el_snapshot_incluidas_las_proyecciones_sin_tabla()
    {
        using var contexto = CrearContexto();
        var migraciones = contexto.GetService<IMigrationsAssembly>();
        var ultima = migraciones.CreateMigration(migraciones.Migrations.Last().Value, contexto.Database.ProviderName!);
        var destino = ultima.TargetModel;
        var proyeccion = destino.FindEntityType(typeof(CaeManagerDbContext).FullName + "+AccesoPorParticipacion");
        proyeccion.Should().NotBeNull();
        proyeccion!.GetTableName().Should().BeNull();
        destino.ToDebugString(MetadataDebugStringOptions.LongDefault)
            .Should().Be(migraciones.ModelSnapshot!.Model.ToDebugString(MetadataDebugStringOptions.LongDefault));
        contexto.Database.HasPendingModelChanges().Should().BeFalse(
            "el último Designer y el snapshot podrían coincidir entre sí y omitir un cambio de configuración de EF");
    }

    [Fact]
    public void La_eleccion_de_Empresa_precede_al_plazo_mensual_y_ambos_conservan_la_via_de_alta()
    {
        var eleccion = new EligeEmpresaYAdmiteEspecificosInbound();
        var mensual = new AnadeToleranciaMensualDias();
        const string parametros = "CaeManager.Domain.Configuracion.ParametroSistema";
        const string permiso = "CaeManager.Domain.Inbound.ConsentimientoLectura.ConsentimientoLecturaDocumental";
        foreach (var turno in new Migration[] { eleccion, mensual })
        {
            turno.TargetModel.FindEntityType(typeof(Centro).FullName!)!.FindProperty(nameof(Centro.ViaAlta))
                .Should().NotBeNull();
            var empresa = turno.TargetModel.FindEntityType(permiso)!.FindProperty("EmpresaPropiaElegidaId")!;
            empresa.IsNullable.Should().BeTrue();
            empresa.GetColumnName().Should().Be("EmpresaId");
        }
        eleccion.TargetModel.FindEntityType(parametros)!.FindProperty("ToleranciaMensualDias").Should().BeNull();
        var plazo = mensual.TargetModel.FindEntityType(parametros)!.FindProperty("ToleranciaMensualDias")!;
        plazo.IsNullable.Should().BeFalse();
        plazo.GetDefaultValue().Should().Be(7);
        mensual.UpOperations.Select(o => o.GetType()).Should().Equal(typeof(AddColumnOperation), typeof(AddCheckConstraintOperation));
        var alta = mensual.UpOperations.OfType<AddColumnOperation>().Should().ContainSingle().Which;
        alta.Table.Should().Be("ParametrosSistema");
        alta.Name.Should().Be(plazo.Name);
        alta.DefaultValue.Should().Be(7);
        alta.IsNullable.Should().BeFalse();
        var limite = mensual.UpOperations.OfType<AddCheckConstraintOperation>().Should().ContainSingle().Which;
        limite.Table.Should().Be(alta.Table);
        limite.Name.Should().Be("CK_ParametrosSistema_ToleranciaMensualDias");
        limite.Sql.Should().Be("\"ToleranciaMensualDias\" > 0");
    }

    [Fact]
    public void Las_altas_de_produccion_deben_indicar_la_via_en_el_constructor()
    {
        var grafo = new GrafoDeLlamadasIl([
            typeof(ICommand).Assembly, typeof(Centro).Assembly, typeof(CaeManagerDbContext).Assembly,
            ReflexionArquitecturaHelper.CargarAssembly("CaeManager.Web"),
        ]);
        var explicito = typeof(Centro).GetConstructors().Single(c =>
            c.GetParameters().Any(p => p.ParameterType == typeof(ViaAltaCentro) && !p.IsOptional));
        grafo.QueReferencian(explicito).Should().Contain(m =>
            m.DeclaringType!.Assembly == typeof(ICommand).Assembly, "el detector debe ver las altas de aplicación");
        foreach (var constructor in typeof(Centro).GetConstructors().Where(c => c != explicito))
            grafo.QueReferencian(constructor).Should().BeEmpty("la sobrecarga de compatibilidad se reserva a las pruebas");
    }

    [Fact]
    public void La_via_es_inmutable_y_la_migracion_permite_que_la_version_anterior_siga_escribiendo()
    {
        using var contexto = CrearContexto();
        var propiedad = contexto.Model.FindEntityType(typeof(Centro))!.FindProperty(nameof(Centro.ViaAlta))!;
        propiedad.ClrType.Should().Be(typeof(ViaAltaCentro?));
        propiedad.IsNullable.Should().BeTrue();
        propiedad.GetAfterSaveBehavior().Should().Be(PropertySaveBehavior.Throw);
        var columna = new ViaDeAltaCentro().UpOperations.Single().Should().BeOfType<AddColumnOperation>().Subject;
        columna.Table.Should().Be("Centros");
        columna.Name.Should().Be(nameof(Centro.ViaAlta));
        columna.IsNullable.Should().BeTrue();
        columna.DefaultValue.Should().BeNull();
        columna.DefaultValueSql.Should().BeNull();
    }

    [Theory]
    [InlineData(nameof(Centro.HorarioAcceso), 500)]
    [InlineData(nameof(Centro.ControlAccesosNombre), 200)]
    [InlineData(nameof(Centro.ControlAccesosTelefono), 50)]
    [InlineData(nameof(Centro.TecnicoPrevencionNombre), 200)]
    [InlineData(nameof(Centro.TecnicoPrevencionTelefono), 50)]
    [InlineData(nameof(Centro.TecnicoPrevencionCorreo), 254)]
    public void Los_campos_de_la_ficha_se_guardan_en_Centros_con_sus_limites(string nombre, int limite)
    {
        using var contexto = CrearContexto();
        var tipo = contexto.Model.FindEntityType(typeof(Centro))!;
        tipo.GetTableName().Should().Be("Centros");
        var propiedad = tipo.FindProperty(nombre)!;
        propiedad.IsNullable.Should().BeTrue();
        propiedad.GetMaxLength().Should().Be(limite);
        tipo.GetDeclaredQueryFilters().Should().NotBeEmpty("la ficha conserva el filtro por Tenant propietario y baja lógica");
        var columna = new AnadeFichaCentro().UpOperations.OfType<AddColumnOperation>().Single(c => c.Name == nombre);
        columna.Table.Should().Be("Centros");
        columna.MaxLength.Should().Be(limite);
        columna.IsNullable.Should().BeTrue();
    }

    [Fact]
    public void La_migracion_solo_anade_columnas_opcionales_sin_modificar_las_politicas_RLS()
    {
        var operaciones = new AnadeFichaCentro().UpOperations;
        operaciones.Should().HaveCount(9).And.AllBeOfType<AddColumnOperation>();
        operaciones.Cast<AddColumnOperation>().Should().OnlyContain(c => c.Table == "Centros" && c.IsNullable && c.DefaultValue == null);
        using var contexto = CrearContexto();
        var tipo = contexto.Model.FindEntityType(typeof(Centro))!;
        foreach (var nombre in new[] { nameof(Centro.TrabajosEnAltura), nameof(Centro.EspaciosConfinados), nameof(Centro.AtmosferasExplosivas) })
        {
            tipo.FindProperty(nombre)!.ClrType.Should().Be(typeof(bool?));
            tipo.FindProperty(nombre)!.IsNullable.Should().BeTrue();
        }
    }

    [Fact]
    public void La_auditoria_no_duplica_los_contactos_personales_al_crearlos_ni_al_vaciarlos()
    {
        using var contexto = CrearContexto();
        var centro = new Centro(Guid.NewGuid(), Guid.NewGuid(), "Centro de prueba");
        string[] datos = ["Persona accesos", "600111222", "Persona prevención", "600333444", "prl@example.test"];
        centro.ActualizarFicha("7 a 19", datos[0], datos[1], datos[2], datos[3], datos[4], true, null, null);
        contexto.Centros.Add(centro);
        var metodo = typeof(AuditoriaInterceptor).GetMethod("ConstruirRegistros", BindingFlags.NonPublic | BindingFlags.Static)!;
        List<RegistroAuditoria> Registros() => (List<RegistroAuditoria>)metodo.Invoke(null, [contexto, ActorAuditoria.Normal(Guid.NewGuid())])!;
        var alta = Registros().Should().ContainSingle().Subject;
        foreach (var dato in datos) alta.DatosDespues.Should().NotContain(dato);
        alta.DatosDespues.Should().Contain("***").And.Contain("7 a 19");
        contexto.ChangeTracker.AcceptAllChanges();
        centro.ActualizarFicha(null, null, null, null, null, null, null, null, null);
        var vaciado = Registros().Should().ContainSingle().Subject;
        vaciado.Accion.Should().Be("Modificado");
        foreach (var dato in datos) vaciado.DatosAntes.Should().NotContain(dato);
        vaciado.DatosAntes.Should().Contain("***");
    }

    private static CaeManagerDbContext CrearContexto() => new(
        new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql("Host=localhost;Database=solo-para-construir-el-modelo;Username=x;Password=x",
                n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL")).Options,
        new EphemeralDataProtectionProvider(), new TenantActualAmbiental { TenantId = Guid.NewGuid() });
}
