using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit.Abstractions;

namespace CaeManager.E2ETests.Rendimiento;

/// <summary>
/// <b>Consultas por navegación mejorada</b> de Empresas, Subcontratas e
/// Incidencias: guardián de regresión de la consulta de lista.
///
/// <para>
/// <b>Línea base medida</b> (Gestor CAE de Refrielectric, con
/// <see cref="MedidorConsultasSql"/>): con el prerender de <c>InteractiveServer</c>, una
/// navegación mejorada ejecutaba la pantalla dos veces —una en la pasada de
/// prerender y otra al conectar el circuito, cada una con su
/// <c>DbContext</c>—. Las tres pantallas ya no se prerenderizan
/// (<c>InteractiveServerRenderMode(prerender: false)</c>, como Mi trabajo): la lista se
/// consulta una sola vez, en el circuito. La prueba cuenta el <c>count(*)</c> de la lista
/// (en Subcontratas, el <c>SELECT</c> de la lista, que ya no lleva <c>count(*)</c>) y
/// fija <b>0 en el GET crudo y 1 en la navegación</b>.
/// </para>
///
/// <para>
/// <b>Qué protege y qué no.</b> Se pone en rojo si alguien devuelve el prerender a una de
/// estas pantallas (el GET crudo volvería a consultar la lista) o hace que la navegación
/// ejecute la consulta más de una vez (recarga doble en <c>OnInitializedAsync</c>, una
/// consulta repetida al cambiar un parámetro, un handler que la lanza dos veces). Cuenta
/// comandos SQL sobre la tabla de la pantalla, no milisegundos: un N+1 por fila que consulte
/// OTRA tabla no lo ve. Si un cambio legítimo añade una consulta, se actualiza el techo en
/// el mismo cambio y se dice por qué.
/// </para>
///
/// <para>
/// Antes de quitar el prerender se probó recoger su resultado en el circuito con
/// <c>PersistentComponentState</c>: bajaba 4 a 2 pero ahorraba solo 18–30 ms de esqueleto de
/// carga al usuario, y se descartó (#752). El layout sí lo usa desde el encargo 31 (migas,
/// selector de Tenant beneficiario y gate de términos): son lecturas pequeñas que se repiten en
/// cada visita, y solo se reutilizan con el mismo contexto y dentro de la caducidad de los
/// memos del layout.
/// </para>
/// </summary>
[Collection("AppCollectionConsultasSql")]
public class ConsultasPorNavegacionTests(WebAppFixtureConConsultasSql fixture, ITestOutputHelper salida)
{
    // Gestor CAE nativo de Refrielectric: su Tenant propietario tiene datos en
    // las tres pantallas (el Administrador de la Consultora ve listas vacías
    // sin workspace delegado, y una lista vacía no distingue «se ejecutó la
    // consulta» de «no había nada»).
    private const string Email = Ayudas.EmailGestorRefrielectric;

    // Techos: count(*) de la lista en un GET crudo (sin prerender, ninguna) y en una navegación
    // mejorada (una, la del circuito).
    private const int TechoPrerender = 0;
    private const int TechoNavegacion = 1;
    public static TheoryData<string, string, string> Pantallas => new()
    {
        { "empresas", "SELECT count(*)::int FROM \"Empresas\" AS e", ".tarjeta-fila-acordeon" },
        // Subcontratas no ejecuta count(*) desde que tiene franja de estado: el estado documental no está
        // persistido, así que la consulta trae todas las filas que pasan los filtros, las cuenta por estado
        // y pagina en memoria (ObtenerSubcontratasQuery, camino con estado). Su comando de lista es ese
        // SELECT, uno por pasada, y es el que se cuenta.
        { "subcontratas", "SELECT e.\"Id\", e.\"RazonSocial\", e.\"Cif\", e.\"CreadoEnUtc\", e.\"NivelServicio\"", ".tarjeta-fila-acordeon" },
        { "incidencias", "SELECT count(*)::int FROM \"Incidencias\" AS i", "table.tabla-datos tbody tr" },
    };

    // Presupuesto de comandos SQL TOTALES por navegación mejorada (R-14 del inventario de rendimiento, 2026-11-30): todo lo
    // que el servidor ejecuta entre el clic y el silencio del log —lista de la pantalla, contexto del marco, guard de la
    // cuenta, puertas de términos, campana de avisos, islotes— contado con los set_config del Tenant incluidos, porque cada
    // uno es una ida y vuelta a la base. Es el único guardián de una regresión del MARCO (MainLayout, islotes, selector de
    // Tenant beneficiario activo, gates): el techo de la lista de arriba no la ve.
    //
    // CÓMO SE FIJÓ (HUECO, INFERENCE): NO es un valor medido. Este test solo corre en CI y desde 2026-12-01 GitHub Actions está
    // parado (límite de gasto), y el inventario de rendimiento del 2026-11-30 no recoge ninguna medida del marco posterior al
    // 2026-11-09 (INFERENCE). El valor es una cota superior inferida contando en el código los despachos del marco de una
    // navegación mejorada (solo el circuito: el GET crudo se mide aparte y no entra en este total; contexto del marco: 7
    // Queries; guard y actividad de MainLayout; selector; gates; CampanaAvisos: hasta 6; BuscadorGlobal, asistente) y
    // holgura generosa para los set_config y para el ruido de fondo de la ventana (servicios de fondo y el circuito de la
    // página anterior, que el total no filtra). Con ese número el test detecta una regresión grande del marco; una pequeña
    // no, hasta que se calibre, y la cota puede estar inflada (tiende al falso verde) o, si el total real la supera, dar un
    // primer rojo: ambas cosas se resuelven calibrando. CALIBRARLO en la primera ejecución en CI: cada ejecución, verde o roja
    // una vez medida la navegación, escribe al resultado del test (trx) el total y el desglose por forma de comando; fija
    // entonces el techo en el valor medido más un margen que absorba el ruido de fondo y borra este párrafo.
    // Debe BAJAR cuando bajen R-06 (CampanaAvisos), R-08 (ParametrosSistema) y R-22 (marco y memo de ContextoMarcoDelAmbito).
    // La capa local equivalente, que sí corre en cada compilación, es PresupuestoDespachosDelMarcoTests (Web.Tests).
    private const int PresupuestoComandosPorNavegacion = 80;

    private sealed record Medicion(
        IReadOnlyList<MedidorConsultasSql.ComandoSql> GetCrudo,
        IReadOnlyList<MedidorConsultasSql.ComandoSql> Navegacion);

    // Una sola medición por pantalla (login, GET crudo y esperas de silencio cuestan unos segundos y el bloque de E2E va justo
    // de tiempo): la lista y el presupuesto total se comprueban sobre la misma navegación.
    [Theory]
    [MemberData(nameof(Pantallas))]
    public async Task La_lista_se_consulta_como_mucho_una_vez_por_pasada(
        string ruta, string fragmentoSql, string selectorFila)
    {
        var medicion = await MedirAsync(ruta, selectorFila);
        var consultasDelGetCrudo = MedidorConsultasSql.Contar(medicion.GetCrudo, fragmentoSql);
        var consultasDeLaNavegacion = MedidorConsultasSql.Contar(medicion.Navegacion, fragmentoSql);

        // Control positivo en el circuito: el instrumento ve la consulta de la navegación, y la pantalla
        // tiene filas (una lista vacía también ejecuta la consulta, pero no demuestra que llegó a pintar datos).
        Assert.True(
            consultasDeLaNavegacion >= 1,
            $"Control positivo: la navegación a /{ruta} no ejecutó ninguna consulta «{fragmentoSql}»: el instrumento no ve la lista.");
        Assert.True(
            consultasDelGetCrudo <= TechoPrerender,
            $"/{ruta} no se prerenderiza, pero el GET crudo ejecutó {consultasDelGetCrudo} consultas «{fragmentoSql}»: " +
            "ha vuelto el prerender y con él la carga doble en cada navegación.");
        Assert.True(
            consultasDeLaNavegacion <= TechoNavegacion,
            $"/{ruta}: la navegación mejorada ejecutó {consultasDeLaNavegacion} consultas «{fragmentoSql}» y el techo sin prerender " +
            $"es {TechoNavegacion}: la lista se consulta más de una vez.");

        // R-14: presupuesto de comandos TOTALES de la navegación (el control positivo de arriba garantiza que no es un recuento vacío).
        Assert.True(
            !MedidorConsultasSql.Excede(medicion.Navegacion, PresupuestoComandosPorNavegacion),
            $"Presupuesto de comandos totales: /{ruta} ejecutó {MedidorConsultasSql.ContarTotal(medicion.Navegacion)} comandos SQL por navegación " +
            $"(techo {PresupuestoComandosPorNavegacion}); el GET crudo, {MedidorConsultasSql.ContarTotal(medicion.GetCrudo)}. " +
            $"Desglose: {MedidorConsultasSql.Desglose(medicion.Navegacion)}");
    }

    private async Task<Medicion> MedirAsync(string ruta, string selectorFila)
    {
        await using var contexto = await fixture.Browser.NewContextAsync();
        var page = await contexto.NewPageAsync();
        await Ayudas.IniciarSesionAsync(page, fixture.BaseUrl, Email, Ayudas.ContrasenaUsuariosPrueba);
        await Ayudas.NavegarYEsperarAsync(page, fixture.BaseUrl);

        var medidor = new MedidorConsultasSql(fixture.DirectorioLogs, fixture.PatronFicheroLog);
        await medidor.EsperarSilencioAsync(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30));

        // GET crudo, sin circuito: sin prerender no debe consultar la lista.
        var marcaPrerender = medidor.MarcarAhora();
        var respuesta = await contexto.APIRequest.GetAsync($"{fixture.BaseUrl}/{ruta}");
        Assert.Equal(200, respuesta.Status);
        await medidor.EsperarSilencioAsync(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30));
        var comandosDelGetCrudo = medidor.ComandosDesde(marcaPrerender);

        // Navegación mejorada (NavLink): solo el circuito. Incidencias vuelve a tener su entrada del menú en Operación (PR8, P-6:
        // sin barra de pestañas en Documentos), así que se llega como las demás pantallas.
        var marcaNavegacion = medidor.MarcarAhora();
        var enlace = page.Locator($"a.nav-item[href='{ruta}']").First;
        await Assertions.Expect(enlace).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15_000 });
        await enlace.ClickAsync();
        await Assertions.Expect(page).ToHaveURLAsync(
            new Regex($"/{ruta}$"), new PageAssertionsToHaveURLOptions { Timeout = 15_000 });
        await medidor.EsperarSilencioAsync(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30));
        var comandosDeLaNavegacion = medidor.ComandosDesde(marcaNavegacion);

        // Al resultado del test en cuanto hay medición (también en verde, y antes de la espera de la fila, que puede fallar):
        // es la medición con la que se calibra el presupuesto. Si falla antes (login, GET crudo, clic o silencio del log), no
        // hay medición que escribir.
        salida.WriteLine(
            $"/{ruta}: {MedidorConsultasSql.ContarTotal(comandosDeLaNavegacion)} comandos SQL en la navegación " +
            $"(techo {PresupuestoComandosPorNavegacion}); GET crudo: {MedidorConsultasSql.ContarTotal(comandosDelGetCrudo)}. " +
            $"Desglose: {MedidorConsultasSql.Desglose(comandosDeLaNavegacion)}");

        await Assertions.Expect(page.Locator(selectorFila).First).ToBeVisibleAsync(
            new LocatorAssertionsToBeVisibleOptions { Timeout = 15_000 });

        return new Medicion(comandosDelGetCrudo, comandosDeLaNavegacion);
    }
}
