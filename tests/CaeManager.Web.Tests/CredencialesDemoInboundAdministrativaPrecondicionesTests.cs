using CaeManager.Infrastructure.Persistence.Seed;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Xunit;
using Modo = CaeManager.Infrastructure.Persistence.Seed.CredencialesDemoInboundAdministrativa;

namespace CaeManager.Web.Tests;

/// <summary>
/// El modo <c>--emitir-credenciales-demo-inbound</c> sin base: las negativas que se comprueban antes de abrir el fichero de
/// credenciales y de escribir nada, el plan que decide qué se añade (solo añadir e idempotencia) y la salida. La ejecución sobre
/// una base real (Production, sin correo, contraseña fuera del registro, una repetición que no escribe) la prueba
/// <c>CredencialesDemoInboundAdministrativaTests</c> en la suite de integración.
/// </summary>
public class CredencialesDemoInboundAdministrativaPrecondicionesTests
{
    private const string MontajesDeUnVps =
        "22 1 8:1 / / rw,relatime shared:1 - ext4 /dev/sda1 rw\n" +
        "31 30 0:25 / /dev/shm rw,nosuid,nodev shared:3 - tmpfs tmpfs rw\n";

    private const string Dominio = "demo-ejemplo.es";
    private const string Directorio = "/dev/shm/demo-inbound";
    private const UnixFileMode SoloPropietario = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private static readonly IHostEnvironment Produccion = new Entorno("Production");

    private static IConfiguration Configuracion(params (string Clave, string? Valor)[] valores) =>
        new ConfigurationBuilder().AddInMemoryCollection(valores.ToDictionary(v => v.Clave, v => v.Valor)).Build();

    private static CredencialesDemoInboundAdministrativa.Opciones Bien { get; } = new(Dominio, Directorio, "Production");

    private static Action Validar(IConfiguration configuracion, CredencialesDemoInboundAdministrativa.Opciones opciones, UnixFileMode? modo = SoloPropietario) =>
        () => CredencialesDemoInboundAdministrativa.ValidarPrecondiciones(configuracion, Produccion, opciones, MontajesDeUnVps, esLinux: true, modo);

    [Fact]
    public void El_argumento_y_las_opciones_salen_de_su_propia_seccion()
    {
        CredencialesDemoInboundAdministrativa.ArgumentoEmitir.Should().Be("--emitir-credenciales-demo-inbound");

        var opciones = CredencialesDemoInboundAdministrativa.LeerOpciones(Configuracion(
            ("InboundCredencialesDemo:ConfirmarEntorno", "Production"), ("InboundCredencialesDemo:DominioCorreo", Dominio),
            ("InboundCredencialesDemo:DirectorioCredenciales", Directorio),
            // Las de la siembra del lote no se leen: cada modo se confirma con sus propias claves.
            ("InboundDemo:ConfirmarEntorno", "Otro"), ("InboundDemo:DominioCorreo", "otro.es")));

        opciones.Should().Be(Bien);
    }

    [Fact]
    public void Con_todo_en_orden_no_se_niega()
    {
        Validar(Configuracion(), Bien).Should().NotThrow();
    }

    [Theory]
    [InlineData("")]
    [InlineData("production")]
    [InlineData("Development")]
    [InlineData("Staging")]
    public void Sin_el_entorno_confirmado_exactamente_se_niega(string confirmado)
    {
        Validar(Configuracion(), Bien with { EntornoConfirmado = confirmado })
            .Should().Throw<InvalidOperationException>().WithMessage("*InboundCredencialesDemo:ConfirmarEntorno*");
    }

    [Theory]
    [InlineData("DatosPrueba:Activo")]
    [InlineData("DatosPrueba:Inbound:Activo")]
    [InlineData("DatosPrueba:Inbound:AccesoFisico")]
    public void Con_la_siembra_local_activa_se_niega_porque_usaria_la_contrasena_compartida(string clave)
    {
        Validar(Configuracion((clave, "true")), Bien)
            .Should().Throw<InvalidOperationException>().WithMessage("*CredencialesDemo*");
    }

    [Theory]
    [InlineData("caemanager.local")]
    [InlineData("")]
    [InlineData("sin-punto")]
    public void Un_dominio_de_la_siembra_local_o_mal_formado_se_niega_con_la_clave_de_este_modo(string dominio)
    {
        var rechazo = Validar(Configuracion(), Bien with { DominioCorreo = dominio })
            .Should().Throw<InvalidOperationException>()
            .Where(ex => ex.Message.Contains("InboundCredencialesDemo:DominioCorreo") && !ex.Message.Contains("DemoDireccion")).Which;

        CredencialesDemoInboundAdministrativa.MensajeDeInterrupcion(rechazo).Should()
            .Contain(rechazo.Message).And.NotContain("DemoDireccion").And.NotContain("Causa:");
    }

    [Theory]
    [InlineData("")]
    [InlineData("credenciales")]
    public void Un_directorio_que_no_es_una_ruta_absoluta_se_niega_con_la_clave_de_este_modo(string directorio)
    {
        Validar(Configuracion(), Bien with { DirectorioCredenciales = directorio })
            .Should().Throw<InvalidOperationException>()
            .Where(ex => ex.Message.Contains("InboundCredencialesDemo:DirectorioCredenciales") && !ex.Message.Contains("DemoDireccion"));
    }

    [Fact]
    public void Un_directorio_que_no_esta_en_memoria_se_niega()
    {
        Validar(Configuracion(), Bien with { DirectorioCredenciales = "/var/lib/credenciales" })
            .Should().Throw<InvalidOperationException>().WithMessage("*tmpfs*");
    }

    [Fact]
    public void Un_directorio_que_otros_pueden_leer_se_niega()
    {
        Validar(Configuracion(), Bien, SoloPropietario | UnixFileMode.GroupRead | UnixFileMode.OtherRead)
            .Should().Throw<InvalidOperationException>().WithMessage("*0700*");
    }

    [Fact]
    public void Fuera_de_Linux_se_niega()
    {
        var validar = () => CredencialesDemoInboundAdministrativa.ValidarPrecondiciones(
            Configuracion(), Produccion, Bien, MontajesDeUnVps, esLinux: false, SoloPropietario);

        validar.Should().Throw<InvalidOperationException>().WithMessage("*Linux*");
    }

    [Fact]
    public void La_cuenta_de_porteria_va_al_dominio_del_lote_con_la_parte_local_de_Development()
    {
        CredencialesDemoInboundAdministrativa.EmailPorteria(Dominio).Should().Be("porteria.deltasur.inbound@" + Dominio);
        CredencialesDemoInboundAdministrativa.EmailPorteria(Dominio).Split('@')[0]
            .Should().Be(AccesoFisicoDemoSeeder.EmailPorteriaTce.Split('@')[0]);
    }

    // ── El plan: solo añadir e idempotencia ─────────────────────────────────

    private static readonly IReadOnlySet<int> Ninguno = new HashSet<int>();

    private static Modo.Observado NadaHecho { get; } = new(
        CuentaExiste: false, CuentaSinRoles: false, CuentaConTerminos: false, AsignacionExiste: false,
        new HashSet<Modo.EvidenciaRequerida>(), Ninguno, Ninguno);

    private static Modo.Observado TodoHecho { get; } = new(
        CuentaExiste: true, CuentaSinRoles: false, CuentaConTerminos: true, AsignacionExiste: true,
        Modo.EvidenciasDelRecorrido.ToHashSet(), new HashSet<int> { 0, 1 }, new HashSet<int> { 0, 1 });

    [Fact]
    public void Sobre_el_lote_recien_sembrado_lo_anade_todo()
    {
        var plan = Modo.Planificar(NadaHecho);

        plan.CrearCuenta.Should().BeTrue();
        plan.AnadirRol.Should().BeTrue();
        plan.AceptarTerminos.Should().BeTrue();
        plan.AnadirAsignacion.Should().BeTrue();
        plan.Evidencias.Should().Equal(Modo.EvidenciasDelRecorrido);
        plan.Credenciales.Should().Equal(0, 1);
    }

    [Fact]
    public void Las_evidencias_del_recorrido_son_los_cuatro_requisitos_que_bloquean_en_Zaragoza_para_Laura_Javier_y_su_Empresa()
    {
        Modo.EvidenciasDelRecorrido.Should().HaveCount(6).And.OnlyHaveUniqueItems();
        Modo.EvidenciasDelRecorrido.Select(e => e.Tipo).Distinct().Should().BeEquivalentTo(
        [
            InboundDemoSeeder.TipoTrabajosEnAltura, "Formación PRL del puesto",
            "Seguro de Responsabilidad Civil", "Certificado de estar al corriente con la Seguridad Social",
        ]);
        Modo.EvidenciasDelRecorrido.Should().NotContain(e => e.Tipo == "Certificado de aptitud médica", "D7: el recorrido de staging no usa tipos de salud");
        Modo.Trabajadores.Should().Equal(("Laura", "Gimeno Royo"), ("Javier", "Lasheras Pina"));
    }

    [Fact]
    public void Una_segunda_ejecucion_no_anade_nada()
    {
        var plan = Modo.Planificar(TodoHecho);

        plan.Vacio.Should().BeTrue();
        plan.Evidencias.Should().BeEmpty();
        plan.Credenciales.Should().BeEmpty();
    }

    [Fact]
    public void Una_cuenta_que_ya_existe_con_un_rol_no_se_toca_aunque_le_falten_los_terminos()
    {
        var plan = Modo.Planificar(TodoHecho with { CuentaConTerminos = false });

        plan.CrearCuenta.Should().BeFalse();
        plan.AnadirRol.Should().BeFalse("la cuenta ya tiene un rol: no se cambia ni se añade otro");
        plan.AceptarTerminos.Should().BeFalse("la aceptación de términos solo se completa en un alta cortada sin rol");
        plan.Vacio.Should().BeTrue();
    }

    [Fact]
    public void Una_cuenta_cortada_sin_rol_se_completa_sin_crearla_otra_vez()
    {
        var plan = Modo.Planificar(TodoHecho with { CuentaSinRoles = true, CuentaConTerminos = false });

        plan.CrearCuenta.Should().BeFalse();
        plan.AnadirRol.Should().BeTrue();
        plan.AceptarTerminos.Should().BeTrue();
    }

    [Fact]
    public void Solo_anade_lo_que_falta_una_evidencia_existente_en_cualquier_estado_no_se_repite()
    {
        var existentes = Modo.EvidenciasDelRecorrido.Where(e => e.Trabajador != 1).ToHashSet();

        var plan = Modo.Planificar(TodoHecho with { EvidenciasExistentes = existentes, ConEvidenciaAceptada = new HashSet<int> { 0 }, ConCredencialEmitida = new HashSet<int> { 0 } });

        plan.Evidencias.Should().OnlyContain(e => e.Trabajador == 1).And.HaveCount(2);
        plan.Credenciales.Should().Equal([1], "Laura ya tiene una credencial Emitida: no se emite otra");
        plan.CrearCuenta.Should().BeFalse();
        plan.AnadirAsignacion.Should().BeFalse();
    }

    [Fact]
    public void Sin_evidencia_Aceptada_ni_por_anadir_no_se_emite_la_credencial()
    {
        // Las evidencias de Javier existen pero ninguna está Aceptada (rechazadas): no se repiten ni se corrigen, y sin
        // una Aceptada el producto no le emite credencial.
        var plan = Modo.Planificar(TodoHecho with { ConEvidenciaAceptada = new HashSet<int> { 0 }, ConCredencialEmitida = Ninguno });

        plan.Evidencias.Should().BeEmpty();
        plan.Credenciales.Should().Equal(0);
    }

    // ── Salida ──────────────────────────────────────────────────────────────

    [Fact]
    public void Informar_dice_que_anadio_y_sale_con_0_si_cuadra_y_con_1_si_no()
    {
        var (codigo, salida, errores) = Informar(Resultado(["cuenta de portería del Tenant TCE"], "/dev/shm/demo-inbound/c.json", []));
        codigo.Should().Be(0);
        salida.Should().Contain("1 piezas añadidas, ninguna fila modificada").And.Contain("/dev/shm/demo-inbound/c.json")
            .And.Contain("Autoverificación: portería, evidencias y credenciales del recorrido presentes.");
        errores.Should().BeEmpty();

        var (codigoMal, _, erroresMal) = Informar(Resultado([], null, ["sin credencial Emitida del Trabajador 2 del recorrido"]));
        codigoMal.Should().Be(1);
        erroresMal.Should().Contain("Autoverificación FALLIDA").And.Contain("Trabajador 2");
    }

    [Fact]
    public void Una_ejecucion_que_no_escribe_lo_dice_y_no_anuncia_fichero()
    {
        var (codigo, salida, _) = Informar(Resultado([], null, []));

        codigo.Should().Be(0);
        salida.Should().Contain("ya estaba todo y esta ejecución no ha escrito datos")
            .And.Contain("sin fichero nuevo").And.Contain("contraseña en el fichero: no (ya existía)");
    }

    [Fact]
    public void El_mensaje_de_interrupcion_lleva_el_tipo_y_el_mensaje_y_como_reanudar_sin_la_traza()
    {
        Exception excepcion;
        try { throw new IOException("disco lleno", new UnauthorizedAccessException("causa interna")); }
        catch (IOException ex) { excepcion = ex; }

        var mensaje = CredencialesDemoInboundAdministrativa.MensajeDeInterrupcion(excepcion);

        mensaje.Should().Contain("IOException: disco lleno").And.Contain("Causa: UnauthorizedAccessException: causa interna")
            .And.Contain("repitiendo la orden");
        // La traza se busca por su contenido (no por la palabra « at », que depende del idioma del runtime).
        excepcion.StackTrace.Should().NotBeNullOrWhiteSpace("control positivo: la excepción se lanzó y tiene traza");
        mensaje.Should().NotContain(excepcion.StackTrace!.Trim()).And.NotContain(nameof(El_mensaje_de_interrupcion_lleva_el_tipo_y_el_mensaje_y_como_reanudar_sin_la_traza));
    }

    private static (int Codigo, string Salida, string Errores) Informar(CredencialesDemoInboundAdministrativa.Resultado resultado)
    {
        using var salida = new StringWriter();
        using var errores = new StringWriter();
        var codigo = CredencialesDemoInboundAdministrativa.Informar(resultado, "Production", salida, errores);
        return (codigo, salida.ToString(), errores.ToString());
    }

    private static CredencialesDemoInboundAdministrativa.Resultado Resultado(
        IReadOnlyList<string> anadido, string? fichero, IReadOnlyList<string> discrepancias) => new(
        "porteria.deltasur.inbound@" + Dominio, ContrasenaEntregada: fichero is not null, fichero, anadido,
        ["  Tenant TCE: evidencias Aceptadas del recorrido 6 de 6, credenciales Emitidas 2 de 2."], discrepancias);

    private sealed class Entorno(string nombre) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = nombre;
        public string ApplicationName { get; set; } = "CaeManager.Web.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
