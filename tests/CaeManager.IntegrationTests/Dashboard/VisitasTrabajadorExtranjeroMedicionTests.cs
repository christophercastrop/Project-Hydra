using CaeManager.Application.Dashboard;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Proyectos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Dashboard;

/// <summary>
/// Las unidades de la visita de Trabajador extranjero que valora el Operador CAE externo (decisión de Chris,
/// 2026-10-20) contra PostgreSQL: los límites del mes son días civiles (el 1 y el 1 del mes siguiente), no la
/// medianoche de Madrid expresada en UTC, que cae el día anterior y desplazaría un día cada límite. Y, acotadas a
/// un tramo de vigencia de la Asignación de Operación, solo cuentan las Visitas que empiezan dentro del tramo. Qué
/// asignación cuenta lo decide la foto guardada en ella, como en «Exportar extranjeros del mes».
/// </summary>
public class VisitasTrabajadorExtranjeroMedicionTests : IAsyncLifetime
{
    private const string Pasaporte = "AB123456";
    private const string OtroPasaporte = "CD234567";
    private const string NieValido = "X1234567L";
    private const string DniValido = "77189989B";

    private static readonly MesCuadroDireccion Octubre = new(2025, 10);

    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Dictionary<string, Guid> _trabajadorPorDocumento = [];

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();

        var cliente = Empresa.CrearComoCliente("Cliente Visitas Extranjeros S.L.", "B12345674", false, null, null);
        var empresa = new Empresa("Contrata Visitas Extranjeros S.L.", "B87654323");
        contexto.Empresas.AddRange(cliente, empresa);
        await contexto.SaveChangesAsync();

        var centro = new Centro(cliente.Id, empresa.Id, "Centro Visitas Extranjeros");
        var recurrente = Trabajador.DeEmpresa(empresa.Id, "Amina", "Benali", Pasaporte);
        var otro = Trabajador.DeEmpresa(empresa.Id, "Ion", "Popescu", OtroPasaporte);
        var nacional = Trabajador.DeEmpresa(empresa.Id, "Ana", "García", DniValido);
        contexto.Centros.Add(centro);
        contexto.Trabajadores.AddRange(recurrente, otro, nacional);
        await contexto.SaveChangesAsync();
        (_trabajadorPorDocumento[Pasaporte], _trabajadorPorDocumento[OtroPasaporte], _trabajadorPorDocumento[DniValido]) = (recurrente.Id, otro.Id, nacional.Id);

        // 30-sep y 1-nov quedan fuera de octubre; el 1 y el 31 dentro. El 31 lleva dos extranjeros, así que un
        // límite desplazado un día (30-sep dentro, 31-oct fuera) daría 2 en vez de 3.
        var dia30Sep = new Visita(centro.Id, new DateOnly(2025, 9, 30), new DateOnly(2025, 9, 30), null);
        var dia1 = new Visita(centro.Id, new DateOnly(2025, 10, 1), new DateOnly(2025, 10, 1), null);
        var dia15 = new Visita(centro.Id, new DateOnly(2025, 10, 15), new DateOnly(2025, 10, 15), null);
        var dia31 = new Visita(centro.Id, new DateOnly(2025, 10, 31), new DateOnly(2025, 10, 31), null);
        var dia1Nov = new Visita(centro.Id, new DateOnly(2025, 11, 1), new DateOnly(2025, 11, 1), null);
        contexto.Visitas.AddRange(dia30Sep, dia1, dia15, dia31, dia1Nov);
        await contexto.SaveChangesAsync();

        contexto.VisitasTrabajadores.AddRange(
            new VisitaTrabajador(dia30Sep.Id, recurrente),
            new VisitaTrabajador(dia1.Id, recurrente),
            new VisitaTrabajador(dia15.Id, nacional),
            new VisitaTrabajador(dia31.Id, recurrente),
            new VisitaTrabajador(dia31.Id, otro),
            new VisitaTrabajador(dia1Nov.Id, recurrente));

        // Altas por tramo: el Centro se da de alta el 20-oct, una Obra el 5-oct y un Evento el 25-oct (no cuenta).
        var obra = Proyecto.Crear(cliente.Id, centro.Id, "Obra de octubre", new DateOnly(2025, 10, 5), null, null);
        var evento = Proyecto.Crear(cliente.Id, centro.Id, "Evento de octubre", new DateOnly(2025, 10, 25), new DateOnly(2025, 10, 26), null, TipoProyecto.Evento);
        contexto.Proyectos.AddRange(obra, evento);
        await contexto.SaveChangesAsync();
        await contexto.Centros.Where(c => c.Id == centro.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.CreadoEnUtc, new DateTime(2025, 10, 20, 9, 0, 0, DateTimeKind.Utc)));
        await contexto.Proyectos.Where(p => p.Id == obra.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.CreadoEnUtc, new DateTime(2025, 10, 5, 9, 0, 0, DateTimeKind.Utc)));
        await contexto.Proyectos.Where(p => p.Id == evento.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.CreadoEnUtc, new DateTime(2025, 10, 25, 9, 0, 0, DateTimeKind.Utc)));
    }

    public async Task DisposeAsync() => await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task Cuenta_las_Visitas_del_dia_1_y_del_ultimo_dia_del_mes_y_no_las_de_los_dias_vecinos()
    {
        await using var contexto = CrearContexto();

        var medida = await Medicion(contexto).MedirAsync(Octubre, DateTime.UtcNow.AddMinutes(1), CancellationToken.None, medirDocumental: false);

        medida.VisitasTrabajadorExtranjero.Should().Be(3,
            "1-oct (uno) y 31-oct (dos) cuentan; 30-sep y 1-nov no; el Trabajador con DNI tampoco");
    }

    [Fact]
    public async Task Acotadas_a_un_tramo_de_vigencia_solo_cuentan_las_Visitas_que_empiezan_dentro()
    {
        await using var contexto = CrearContexto();
        var medicion = Medicion(contexto);
        var corte = DateTime.UtcNow.AddMinutes(1);
        var mitad = new DateTime(2025, 10, 15, 10, 0, 0, DateTimeKind.Utc);

        var segundaMitad = await medicion.MedirUnidadesOperadorAsync([new TramoDeVigencia(mitad, Octubre.FinUtc)], corte, CancellationToken.None);
        var primeraMitad = await medicion.MedirUnidadesOperadorAsync([new TramoDeVigencia(Octubre.InicioUtc, mitad)], corte, CancellationToken.None);
        var mesEntero = await medicion.MedirUnidadesOperadorAsync([new TramoDeVigencia(Octubre.InicioUtc, Octubre.FinUtc)], corte, CancellationToken.None);

        segundaMitad.VisitasTrabajadorExtranjero.Should().Be(2, "solo la Visita del 31 cae en la segunda mitad");
        primeraMitad.VisitasTrabajadorExtranjero.Should().Be(1, "solo la Visita del 1 cae en la primera mitad");
        mesEntero.VisitasTrabajadorExtranjero.Should().Be(3, "el mes entero coincide con la medición del mes");

        segundaMitad.AltasCentros.Should().Be(1, "el Centro se dio de alta el 20");
        primeraMitad.AltasCentros.Should().Be(0);
        primeraMitad.ObrasNuevas.Should().Be(1, "la Obra se dio de alta el 5");
        segundaMitad.ObrasNuevas.Should().Be(0, "el Evento del 25 no es una Obra");
        mesEntero.Should().Be(new UnidadesOperadorCae(1, 1, 3));

        var medida = await medicion.MedirAsync(Octubre, corte, CancellationToken.None, medirDocumental: false);
        (medida.AltasCentros, medida.ObrasNuevas).Should().Be((1, 1), "control: el mes entero da lo mismo por las dos vías");
    }

    /// <summary>
    /// La serie mide varios meses de una pasada (prueba de flujos 2026-10-21, fila 16): cada mes recibe solo lo suyo
    /// —los límites civiles de las Visitas y las altas por instante— y coincide con su medición suelta.
    /// </summary>
    [Fact]
    public async Task Varios_meses_de_una_pasada_reparten_cada_cifra_en_su_mes()
    {
        await using var contexto = CrearContexto();
        var medicion = Medicion(contexto);
        var corte = DateTime.UtcNow.AddMinutes(1);
        MesCuadroDireccion[] meses = [new(2025, 9), Octubre, new(2025, 11)];

        var deUnaPasada = await medicion.MedirMesesAsync(
            meses.Select(m => new MesAMedir(m, corte)).ToList(), CancellationToken.None, medirDocumental: false);

        deUnaPasada.Select(m => m.Medida.VisitasTrabajadorExtranjero).Should().Equal(1, 3, 1);
        deUnaPasada.Select(m => m.Medida.AltasCentros).Should().Equal(0, 1, 0);
        deUnaPasada.Select(m => m.Medida.ObrasNuevas).Should().Equal(0, 1, 0);

        // La vida de los Trabajadores repartida por mes, cada uno con su corte al final del mes: el pasaporte recurrente se
        // da de alta en septiembre, el otro pasaporte en octubre y el DNI en octubre, que se elimina en noviembre.
        await FijarVidaAsync(contexto, Pasaporte, new DateTime(2025, 9, 10, 9, 0, 0, DateTimeKind.Utc), null);
        await FijarVidaAsync(contexto, OtroPasaporte, new DateTime(2025, 10, 10, 9, 0, 0, DateTimeKind.Utc), null);
        await FijarVidaAsync(contexto, DniValido, new DateTime(2025, 10, 12, 9, 0, 0, DateTimeKind.Utc), new DateTime(2025, 11, 10, 9, 0, 0, DateTimeKind.Utc));

        var alFinalDeCadaMes = await medicion.MedirMesesAsync(
            meses.Select(m => new MesAMedir(m, m.FinUtc)).ToList(), CancellationToken.None, medirDocumental: false);

        alFinalDeCadaMes.Select(m => m.Medida.AltasTrabajadores).Should().Equal(1, 2, 0);
        alFinalDeCadaMes.Select(m => m.Medida.BajasTrabajadores).Should().Equal(0, 0, 1);
        alFinalDeCadaMes.Select(m => m.Medida.TrabajadoresActivos).Should().Equal(1, 3, 2);
        alFinalDeCadaMes.Select(m => m.Medida.ExtranjerosActivos).Should().Equal(1, 2, 2);
        alFinalDeCadaMes.Select(m => m.Medida.CentrosActivos).Should().Equal(0, 1, 1);
        alFinalDeCadaMes.Select(m => m.Medida.VisitasTrabajadorExtranjero).Should().Equal([0, 0, 0],
            "las Visitas se crearon hoy: con el corte en 2025 aún no existían");
    }

    /// <summary>
    /// Qué asignación cuenta en un mes medido en vivo: la foto que guardó, no el documento actual del Trabajador. El
    /// pasaporte cuenta y el NIE no; la casilla marcada a mano manda sobre el documento, en los dos sentidos.
    /// </summary>
    [Fact]
    public async Task Un_mes_medido_en_vivo_cuenta_las_asignaciones_marcadas_como_extranjero_cobrable()
    {
        await using var contexto = CrearContexto();
        var (conNie, nieMarcado, pasaporteDesmarcado) = await SembrarDiciembreAsync(contexto);

        var diciembre = await MedirDiciembreAsync(contexto);

        diciembre.Should().Be(2, "cuentan el pasaporte y el NIE marcado a mano; no el NIE sin marcar ni el pasaporte desmarcado");
        diciembre.Should().Be(await AsignacionesCobrablesAsync(contexto), "en un mes medido en vivo es el mismo recuento que la exportación");
        new[] { conNie, nieMarcado, pasaporteDesmarcado }.Should().OnlyHaveUniqueItems("control: son Trabajadores distintos");
    }

    /// <summary>Corregir la casilla o eliminar al Trabajador después de la Visita no cambia un mes ya gestionado.</summary>
    [Fact]
    public async Task Corregir_o_eliminar_al_Trabajador_despues_no_cambia_el_recuento_en_vivo()
    {
        await using var contexto = CrearContexto();
        var (conNie, nieMarcado, _) = await SembrarDiciembreAsync(contexto);

        await contexto.Trabajadores.Where(t => t.Id == conNie)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.MarcaExtranjeroCobrable, (bool?)true));
        await contexto.Trabajadores.Where(t => t.Id == nieMarcado)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.MarcaExtranjeroCobrable, (bool?)null));
        await FijarVidaAsync(contexto, Pasaporte, new DateTime(2025, 9, 10, 9, 0, 0, DateTimeKind.Utc), DateTime.UtcNow);

        (await MedirDiciembreAsync(contexto)).Should().Be(2, "la asignación conserva la foto que se tomó al crearla");
    }

    /// <summary>Con el ámbito en otro Tenant beneficiario no se cuenta ninguna asignación de este.</summary>
    [Fact]
    public async Task Las_asignaciones_de_un_Tenant_no_se_cuentan_en_otro()
    {
        await using var contexto = CrearContexto();
        await SembrarDiciembreAsync(contexto);
        var otroTenant = Guid.NewGuid();
        await using var contextoAjeno = CrearContexto(otroTenant);

        (await MedirDiciembreAsync(contextoAjeno, otroTenant)).Should().Be(0);
        (await MedirDiciembreAsync(contexto)).Should().Be(2, "control: en su Tenant sí cuentan");
    }

    /// <summary>
    /// Una Visita del 10 de diciembre con cuatro asignaciones: pasaporte, NIE, NIE marcado a mano como cobrable y
    /// pasaporte marcado a mano como no cobrable.
    /// </summary>
    private async Task<(Guid ConNie, Guid NieMarcado, Guid PasaporteDesmarcado)> SembrarDiciembreAsync(CaeManagerDbContext contexto)
    {
        var recurrente = await contexto.Trabajadores.SingleAsync(t => t.Id == _trabajadorPorDocumento[Pasaporte]);
        var desmarcado = await contexto.Trabajadores.SingleAsync(t => t.Id == _trabajadorPorDocumento[OtroPasaporte]);
        desmarcado.FijarMarcaExtranjeroCobrable(false);
        var conNie = Trabajador.DeEmpresa(recurrente.EmpresaId!.Value, "Nadia", "Haddad", NieValido);
        var nieMarcado = Trabajador.DeEmpresa(recurrente.EmpresaId!.Value, "Omar", "Saidi", "Y1234567X");
        nieMarcado.FijarMarcaExtranjeroCobrable(true);
        contexto.Trabajadores.AddRange(conNie, nieMarcado);

        var centroId = await contexto.Centros.Select(c => c.Id).SingleAsync();
        var visita = new Visita(centroId, new DateOnly(2025, 12, 10), new DateOnly(2025, 12, 10), null);
        contexto.Visitas.Add(visita);
        await contexto.SaveChangesAsync();
        contexto.VisitasTrabajadores.AddRange(
            new VisitaTrabajador(visita.Id, recurrente), new VisitaTrabajador(visita.Id, conNie),
            new VisitaTrabajador(visita.Id, nieMarcado), new VisitaTrabajador(visita.Id, desmarcado));
        await contexto.SaveChangesAsync();
        return (conNie.Id, nieMarcado.Id, desmarcado.Id);
    }

    private async Task<int?> MedirDiciembreAsync(CaeManagerDbContext contexto, Guid? tenant = null) =>
        (await Medicion(contexto, tenant).MedirAsync(
            new MesCuadroDireccion(2025, 12), DateTime.UtcNow.AddMinutes(1), CancellationToken.None, medirDocumental: false))
        .VisitasTrabajadorExtranjero;

    /// <summary>Las filas que «Exportar extranjeros del mes» lee para diciembre: la foto de las Visitas no canceladas.</summary>
    private static Task<int> AsignacionesCobrablesAsync(CaeManagerDbContext contexto) =>
        contexto.VisitasTrabajadores
            .Join(contexto.Visitas, vt => vt.VisitaId, v => v.Id, (vt, v) => new { vt, v })
            .CountAsync(x => x.vt.EsExtranjeroCobrable && !x.v.EstaCancelada
                             && x.v.FechaInicio >= new DateOnly(2025, 12, 1) && x.v.FechaInicio < new DateOnly(2026, 1, 1));

    private async Task FijarVidaAsync(CaeManagerDbContext contexto, string documento, DateTime altaUtc, DateTime? bajaUtc)
    {
        var id = _trabajadorPorDocumento[documento];
        await contexto.Trabajadores.Where(t => t.Id == id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.CreadoEnUtc, altaUtc)
                .SetProperty(t => t.EstaEliminado, bajaUtc != null)
                .SetProperty(t => t.EliminadoEnUtc, bajaUtc));
    }

    private MedicionMensualCuadroDireccion Medicion(CaeManagerDbContext contexto, Guid? tenant = null) =>
        new(new TenantActualAmbiental { TenantId = tenant ?? _tenant }, contexto, contexto, contexto, contexto, contexto, mediator: null!,
            proyectosContext: contexto, visitasContext: contexto);

    private CaeManagerDbContext CrearContexto(Guid? tenant = null)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = tenant ?? _tenant };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }
}
