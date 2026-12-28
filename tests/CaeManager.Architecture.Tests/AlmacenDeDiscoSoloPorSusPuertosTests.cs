using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Architecture.Tests.Soporte;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.FileStorage;
using CaeManager.Infrastructure.Inbound.FileStorage;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <b>El tipo concreto <see cref="DiskFileStorageService"/> no se referencia fuera de su registro y de su lectura entre
/// Tenants, y esa lectura solo la consume el adaptador de Inbound.</b>
///
/// <para>
/// <see cref="DiskFileStorageService"/> implementa solo <see cref="IFileStorageService"/> (el almacenamiento del Tenant
/// activo). La única lectura que cruza Tenants es un método <c>internal</c> suyo que expone
/// <c>LecturaDeDiscoDelTenantPropietario</c> (también <c>internal</c>) como <see cref="IAlmacenArchivosDelTenantPropietario"/>, en otra
/// instancia: quien tenga el almacén por <see cref="IFileStorageService"/> no la alcanza con un cast ni con
/// <c>dynamic</c>. Desde ADR-013 M2 (K-3), <see cref="IAlmacenOriginalesInbound"/> lo implementa
/// <see cref="AdaptadorAlmacenOriginalesInbound"/>, en el módulo Inbound, sobre esa lectura. Cualquier clase que pidiera el
/// concreto o la lectura entre Tenants abriría archivos de otro Tenant sin pasar por el escaneo de consumidores de
/// <c>ConsumidoresDelLectorInboundAcotadosTests</c>, y ningún test de comportamiento lo vería.
/// </para>
///
/// <para>
/// Tres instrumentos, porque cada uno ve algo que los otros no: los identificadores de C# de <c>src</c> (Roslyn, sin
/// comentarios ni literales; ven el uso en un cuerpo de método y en Program.cs), la reflexión sobre constructores, campos y
/// propiedades (ve una inyección aunque el tipo se escriba con otro alias) y el IL de firmas y cuerpos de Application, Web
/// e Infrastructure (ve un <c>GetRequiredService&lt;…&gt;()</c>, un <c>typeof</c> o un cast compilados, se escriban como se
/// escriban). Fuera de <c>src</c>, los tests construyen el concreto a propósito.
/// </para>
///
/// <para>
/// Límites declarados: <c>internal</c> no impide un <c>dynamic</c> ni un <c>new</c> desde otro tipo de Infrastructure; eso
/// lo fija solo el barrido de identificadores y literales de <c>src</c> sobre el nombre del método, de la envoltura y del
/// puerto estrecho. La reflexión sobre miembros no públicos la acota <c>ReflexionNoPublicaCongeladaTests</c> a los usos que
/// hay hoy. Lo que queda no se puede contener en .NET: código del mismo proceso que recorra los metadatos sin nombrar nada
/// (unas <c>BindingFlags</c> calculadas, un recorrido de metadatos que no use ninguno de los nombres congelados, o uno sin
/// <c>BindingFlags</c> que elija el miembro por su forma) llega a cualquier miembro <c>internal</c>. Tampoco se ve lo que haya fuera de <c>src</c> que referencie Infrastructure (por ejemplo,
/// <c>tools/</c>). La contención real de la lectura entre Tenants es la guarda de carpeta que aplica el adaptador sobre
/// la referencia que devolvió la base (y que el almacén repite), no estos trinquetes, que solo hacen visible en la PR un
/// consumidor nuevo. Tampoco fijan qué hace el adaptador por dentro: su test de comportamiento
/// (<c>AdaptadorAlmacenOriginalesInboundTests</c>) cubre <c>AbrirOriginalAsync</c> y la apertura de la Información del Centro
/// (B-29), que pasan por la misma guarda; un método nuevo en el adaptador solo lo vería la revisión de la PR.
/// </para>
/// </summary>
public class AlmacenDeDiscoSoloPorSusPuertosTests
{
    private const string Registro = "src/CaeManager.Infrastructure/DependencyInjection/InfrastructureServiceCollectionExtensions.cs";
    private const string Adaptador = "src/CaeManager.Infrastructure/Inbound/FileStorage/AdaptadorAlmacenOriginalesInbound.cs";
    private const string Almacen = "src/CaeManager.Infrastructure/FileStorage/DiskFileStorageService.cs";
    private const string Lectura = "src/CaeManager.Infrastructure/FileStorage/LecturaDeDiscoDelTenantPropietario.cs";
    private const string NombreDeLaLectura = "LecturaDeDiscoDelTenantPropietario";

    /// <summary>Es <c>internal</c> y este proyecto no tiene <c>InternalsVisibleTo</c> de Infrastructure: se resuelve por nombre, y falla si cambia.</summary>
    private static readonly Type LecturaEntreTenants =
        typeof(DiskFileStorageService).Assembly.GetType($"CaeManager.Infrastructure.FileStorage.{NombreDeLaLectura}", throwOnError: true)!;

    private static readonly string[] FicherosAutorizados =
    [
        // El propio tipo.
        Almacen,
        // Su registro: el concreto y el puerto del Tenant activo, que resuelve la misma instancia.
        Registro,
        // La lectura entre Tenants, que lo envuelve en otra instancia para llamar a su método internal.
        Lectura,
    ];

    /// <summary>Quién nombra la lectura entre Tenants en <c>src</c>: su definición, quien la implementa, su único consumidor y su registro.</summary>
    private static readonly string[] FicherosQueNombranLaLecturaEntreTenants =
    [
        "src/CaeManager.Application/Common/Archivos/IAlmacenArchivosDelTenantPropietario.cs",
        Lectura,
        Adaptador,
        Registro,
    ];

    /// <summary>Quién nombra el puerto de originales Inbound en <c>src</c>: su definición, sus dos consumidores, el adaptador y el registro.</summary>
    private static readonly string[] FicherosQueNombranElPuertoDeOriginales =
    [
        "src/CaeManager.Application/Inbound/ContratosAcceso/EvidenciasInbound/EvidenciasInboundPuertos.cs",
        "src/CaeManager.Application/Inbound/ContratosAcceso/Queries/ObtenerLecturaInbound/ObtenerLecturaInboundQueries.cs",
        "src/CaeManager.Application/Inbound/ContratosAcceso/EvidenciasInbound/RegistrarEvidenciaInboundCommand.cs",
        // B-22: el veredicto previo lee el original para guardar su huella, tras decidir la autoridad.
        "src/CaeManager.Application/Inbound/ContratosAcceso/EvidenciasInbound/VeredictosInboundCommands.cs",
        // B-23 compara el SHA-256 con la evidencia después de comprobar la cartera, el nivel y la autorización X-1.
        "src/CaeManager.Application/Inbound/ContratosAcceso/EvidenciasInbound/DecidirRevalidacionInboundCommand.cs",
        Adaptador,
        Registro,
    ];

    private static readonly string[] Ensamblados = ["CaeManager.Application", "CaeManager.Web", "CaeManager.Infrastructure"];

    [Fact]
    public void Ningun_fichero_de_src_nombra_el_tipo_concreto_fuera_de_su_registro()
    {
        var ficheros = FuentesDeSrc.Analisis
            .Where(f => f.Value.Palabras.ContainsKey(nameof(DiskFileStorageService)))
            .Select(f => f.Key)
            .ToList();

        ficheros.Should().BeEquivalentTo(FicherosAutorizados,
            "quien pida DiskFileStorageService por su tipo concreto llega a la lectura de binarios de otro Tenant sin pasar " +
            "por la lista de consumidores autorizados; se pide por sus puertos");
    }

    [Fact]
    public void Ningun_tipo_inyecta_el_concreto_salvo_su_lectura_entre_Tenants()
    {
        var consumidores = Ensamblados
            .Select(ReflexionArquitecturaHelper.CargarAssembly)
            .SelectMany(a => ReflexionArquitecturaHelper.TiposQueReferencianTipo(a, typeof(DiskFileStorageService)))
            .Where(t => t.DeclaringType != typeof(DiskFileStorageService))
            .Select(t => t.FullName)
            .ToList();
        consumidores.Should().BeEquivalentTo([LecturaEntreTenants.FullName],
            "el concreto se inyecta por IFileStorageService; solo su lectura entre Tenants lo recibe tal cual");

        NombranEnIl(typeof(DiskFileStorageService)).Should().BeEquivalentTo(
            [LecturaEntreTenants, typeof(InfrastructureServiceCollectionExtensions)],
            "un GetRequiredService<DiskFileStorageService>() o un cast a él dentro de un método tampoco");
    }

    /// <summary>
    /// La lectura entre Tenants no se alcanza desde <see cref="IFileStorageService"/>: el concreto no implementa el puerto
    /// estrecho ni expone en público nada que no sea de <see cref="IFileStorageService"/>, así que ni un cast ni
    /// <c>dynamic</c> llegan a ella (la composición real lo fija <c>AdaptadorAlmacenOriginalesInboundTests</c>).
    /// </summary>
    [Fact]
    public void El_almacen_del_Tenant_activo_no_expone_la_lectura_entre_Tenants()
    {
        typeof(IAlmacenArchivosDelTenantPropietario).IsAssignableFrom(typeof(DiskFileStorageService)).Should().BeFalse(
            "un consumidor de IFileStorageService abriría la carpeta de otro Tenant con un cast");
        typeof(DiskFileStorageService).GetInterfaces().Should().BeEquivalentTo([typeof(IFileStorageService)]);

        var publicos = typeof(DiskFileStorageService)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .ToList();
        var delPuerto = typeof(DiskFileStorageService).GetInterfaceMap(typeof(IFileStorageService)).TargetMethods;
        publicos.Should().OnlyContain(m => delPuerto.Contains(m),
            "con dynamic se llega a cualquier miembro público del concreto; solo lo son los de IFileStorageService");
        var interno = typeof(DiskFileStorageService).GetMethod(
            nameof(IAlmacenArchivosDelTenantPropietario.AbrirDelTenantPropietarioAsync), BindingFlags.NonPublic | BindingFlags.Instance);
        interno.Should().NotBeNull("si cambiara de nombre, la comprobación de arriba pasaría sin medir nada");
        interno!.IsAssembly.Should().BeTrue("internal: solo Infrastructure (y sus tests) lo ven");
    }

    /// <summary>
    /// ADR-013 M2 (K-3): la lectura entre Tenants del Núcleo solo la inyecta el adaptador de Inbound, que antes exige que la
    /// referencia sea de la carpeta del Tenant que devolvió la base. Otro consumidor abriría cualquier archivo de cualquier
    /// Tenant con su clave y su Tenant, sin la autoridad de la lectura Inbound.
    /// </summary>
    [Fact]
    public void Solo_el_adaptador_de_Inbound_pide_la_lectura_entre_Tenants()
    {
        var consumidores = Ensamblados
            .Select(ReflexionArquitecturaHelper.CargarAssembly)
            .SelectMany(a => ReflexionArquitecturaHelper.TiposQueReferencianTipo(a, typeof(IAlmacenArchivosDelTenantPropietario)))
            .Select(Exterior)
            .Distinct()
            .ToList();
        consumidores.Should().BeEquivalentTo([typeof(AdaptadorAlmacenOriginalesInbound)],
            "abrir con la carpeta y la clave de otro Tenant solo lo hace el adaptador de los originales Inbound, después de " +
            "comprobar la referencia que devolvió app_inbound_archivo_autorizado");

        NombranEnIl(typeof(IAlmacenArchivosDelTenantPropietario)).Should().BeEquivalentTo(
            [
                typeof(AdaptadorAlmacenOriginalesInbound),
                // Quien la implementa y quien la registra.
                LecturaEntreTenants,
                typeof(InfrastructureServiceCollectionExtensions),
            ],
            "un GetRequiredService<IAlmacenArchivosDelTenantPropietario>() o un cast dentro de un método no lo ve la reflexión");

        // Identificadores y literales: Type.GetType("…IAlmacenArchivosDelTenantPropietario") más GetService(Type) no nombra
        // el tipo en el IL ni en los identificadores, solo en una cadena.
        var ficheros = FicherosQueNombran(FuentesDeSrc.Analisis, nameof(IAlmacenArchivosDelTenantPropietario));
        ficheros.Should().BeEquivalentTo(FicherosQueNombranLaLecturaEntreTenants,
            "el barrido de fuentes ve además un uso en Program.cs, en código que no se haya compilado todavía o en una " +
            "cadena que lo resuelva por reflexión");
        FuentesDeSrc.Analisis[Registro].Palabras[nameof(IAlmacenArchivosDelTenantPropietario)]
            .Should().Be(1, "la composición la registra una vez y no la pide para nada más");
    }

    /// <summary>
    /// ADR-013 M2 (K-3): el almacén de disco del Núcleo ya no implementa el puerto de Inbound; lo implementa solo el
    /// adaptador, y solo la composición lo registra. El barrido de fuentes no excluye ninguna carpeta: enumera cada fichero
    /// que nombra el puerto, también en Application Inbound.
    /// </summary>
    [Fact]
    public void El_puerto_de_originales_Inbound_lo_implementa_solo_el_adaptador_del_modulo_Inbound()
    {
        typeof(DiskFileStorageService).GetInterfaces().Should().NotContain(typeof(IAlmacenOriginalesInbound),
            "el Núcleo no implementa puertos de Inbound (ADR-013 § 4.1, regla 3)");

        var implementaciones = Ensamblados
            .Select(ReflexionArquitecturaHelper.CargarAssembly)
            .SelectMany(ReflexionArquitecturaHelper.TiposDe)
            .Where(t => t is { IsInterface: false } && typeof(IAlmacenOriginalesInbound).IsAssignableFrom(t))
            .ToList();
        implementaciones.Should().BeEquivalentTo([typeof(AdaptadorAlmacenOriginalesInbound)]);
        typeof(AdaptadorAlmacenOriginalesInbound).Namespace.Should().StartWith("CaeManager.Infrastructure.Inbound.");

        var ficheros = FuentesDeSrc.Analisis
            .Where(f => f.Value.Palabras.ContainsKey(nameof(IAlmacenOriginalesInbound)))
            .Select(f => f.Key)
            .ToList();
        ficheros.Should().BeEquivalentTo(FicherosQueNombranElPuertoDeOriginales,
            "la definición, los handlers que deciden antes la autoridad, el adaptador que lo implementa y su registro; " +
            "un fichero nuevo que lo nombre, también en Application Inbound, pasa por esta lista");
        FuentesDeSrc.Analisis[Registro].Palabras[nameof(IAlmacenOriginalesInbound)].Should().Be(1, "un solo registro");
    }

    /// <summary>
    /// La envoltura de la lectura entre Tenants se llama sobre su tipo, no sobre el puerto: quien la construyera (con
    /// <c>new</c> o <c>ActivatorUtilities</c>) no nombraría ni el concreto ni la interfaz. Es <c>internal</c>, y dentro de
    /// Infrastructure solo la nombra su registro.
    /// </summary>
    [Fact]
    public void La_envoltura_de_la_lectura_entre_Tenants_solo_la_nombra_su_registro()
    {
        LecturaEntreTenants.IsPublic.Should().BeFalse("fuera de Infrastructure solo se obtiene por el puerto");
        LecturaEntreTenants.IsSealed.Should().BeTrue();

        NombranEnIl(LecturaEntreTenants).Should().BeEquivalentTo([typeof(InfrastructureServiceCollectionExtensions)],
            "construirla da la lectura entre Tenants sin pasar por el puerto que vigila la lista de consumidores");
        FicherosQueNombran(FuentesDeSrc.Analisis, NombreDeLaLectura)
            .Should().BeEquivalentTo([Lectura, Registro], "ni por su nombre en un literal (ActivatorUtilities, Type.GetType)");
    }

    /// <summary>
    /// <c>internal</c> no impide un <c>dynamic</c> desde otro tipo de Infrastructure, y el IL de esa llamada solo lleva el
    /// nombre del método en una cadena: ningún escaneo de tipos la ve. El nombre sí está en el fuente, como identificador o
    /// como literal, así que lo fija el barrido de <c>src</c>.
    /// </summary>
    [Fact]
    public void El_metodo_de_la_lectura_entre_Tenants_solo_lo_nombran_su_puerto_su_implementacion_y_su_consumidor()
    {
        const string metodo = nameof(IAlmacenArchivosDelTenantPropietario.AbrirDelTenantPropietarioAsync);
        FicherosQueNombran(FuentesDeSrc.Analisis, metodo)
            .Should().BeEquivalentTo(
                ["src/CaeManager.Application/Common/Archivos/IAlmacenArchivosDelTenantPropietario.cs", Almacen, Lectura, Adaptador],
                "un dynamic sobre un IFileStorageService dentro de Infrastructure alcanzaría el método internal del disco");
        FuentesDeSrc.Analisis[Adaptador].Palabras[metodo].Should().Be(1, "el adaptador lo llama una vez, por el puerto");
    }

    /// <summary>
    /// Control de la rama de literales de los dos barridos de arriba: si <c>Literales</c> dejara de poblarse, un nombre
    /// escrito en una cadena (<c>dynamic</c> por reflexión, <c>Type.GetType</c>) pasaría sin que ningún test cayera.
    /// </summary>
    [Fact]
    public void Control_el_barrido_de_fuentes_ve_los_nombres_escritos_en_un_literal()
    {
        var analisis = FuentesDeSrc.AnalizarCSharp(
            $$"""
            class C
            {
                void M()
                {
                    var metodo = "{{nameof(IAlmacenArchivosDelTenantPropietario.AbrirDelTenantPropietarioAsync)}}";
                    var tipo = "CaeManager.Infrastructure.FileStorage.{{NombreDeLaLectura}}";
                    var puerto = System.Type.GetType("{{typeof(IAlmacenArchivosDelTenantPropietario).AssemblyQualifiedName}}");
                }
            }
            """);

        string[] nombres =
        [
            nameof(IAlmacenArchivosDelTenantPropietario.AbrirDelTenantPropietarioAsync),
            NombreDeLaLectura,
            nameof(IAlmacenArchivosDelTenantPropietario),
        ];
        analisis.Literales.Should().NotBeNull();
        analisis.Literales!.Keys.Should().Contain(nombres, "un nombre cualificado en una cadena se parte por sus puntos");
        analisis.Palabras.Keys.Should().NotContain(nombres,
            "los nombres solo están en cadenas: los ve la rama de literales, no la de identificadores");
        // Y los tres barridos pasan por el mismo filtro: con el nombre solo en una cadena, lo ven.
        var sintetico = new Dictionary<string, AnalisisDeFichero> { ["sintetico.cs"] = analisis };
        nombres.Should().OnlyContain(n => FicherosQueNombran(sintetico, n).SequenceEqual(new[] { "sintetico.cs" }));
    }

    [Fact]
    public void Control_los_instrumentos_ven_su_registro_y_una_peticion_dentro_de_un_metodo()
    {
        // Si el registro dejara de nombrar el concreto, la lista se quedaría muerta y el primer test pasaría por vacío.
        FuentesDeSrc.Analisis[Registro].Palabras.Should().ContainKey(nameof(DiskFileStorageService));
        LecturaEntreTenants.GetInterfaces().Should().Contain(typeof(IAlmacenArchivosDelTenantPropietario));
        // El escaneo por reflexión ve a un consumidor por su constructor primario: sin esto, el de la lectura entre
        // Tenants pasaría igual si el helper dejara de ver constructores.
        typeof(AdaptadorAlmacenOriginalesInbound).GetConstructors().Single().GetParameters().Select(p => p.ParameterType)
            .Should().Contain(typeof(IAlmacenArchivosDelTenantPropietario));
        // Y el de IL ve un typeof dentro de un cuerpo, que la reflexión de firmas no ve.
        var sintetico = typeof(ConsumidorSinteticoDeLaLecturaEntreTenants);
        ReflexionArquitecturaHelper.TiposQueNombranTipoEnIl(sintetico.Assembly, typeof(IAlmacenArchivosDelTenantPropietario))
            .Should().Contain(sintetico);
        ReflexionArquitecturaHelper.TiposQueReferencianTipo(sintetico.Assembly, typeof(IAlmacenArchivosDelTenantPropietario))
            .Should().NotContain(sintetico);
    }

    /// <summary>Los ficheros que nombran <paramref name="nombre"/> como identificador o dentro de un literal: el filtro de los tres barridos de la lectura entre Tenants.</summary>
    private static List<string> FicherosQueNombran(IReadOnlyDictionary<string, AnalisisDeFichero> analisis, string nombre) =>
        analisis
            .Where(f => f.Value.Palabras.ContainsKey(nombre) || (f.Value.Literales?.ContainsKey(nombre) ?? false))
            .Select(f => f.Key)
            .ToList();

    private static List<Type> NombranEnIl(Type tipo) => Ensamblados
        .Select(ReflexionArquitecturaHelper.CargarAssembly)
        .SelectMany(a => ReflexionArquitecturaHelper.TiposQueNombranTipoEnIl(a, tipo))
        .Where(t => t != tipo)
        .Distinct()
        .ToList();

    // Los tipos que genera el compilador (máquinas de estado, clausuras) se cuentan como su tipo exterior.
    private static Type Exterior(Type tipo)
    {
        while (tipo.DeclaringType is not null)
            tipo = tipo.DeclaringType;
        return tipo;
    }

    /// <summary>
    /// La versión por defecto de <c>GuardarApuntandoAsync</c> avisa después de guardar y solo vale para dobles de prueba: un
    /// almacén de la aplicación que no la sustituya podría dejar un archivo sin apuntar.
    /// </summary>
    [Fact]
    public void Todo_almacen_de_la_aplicacion_apunta_la_clave_antes_de_escribir()
    {
        var puerto = typeof(CaeManager.Application.Common.IFileStorageService);
        var metodo = puerto.GetMethod(nameof(CaeManager.Application.Common.IFileStorageService.GuardarApuntandoAsync))!;
        var almacenes = new[] { puerto.Assembly, typeof(CaeManager.Infrastructure.FileStorage.DiskFileStorageService).Assembly, typeof(Program).Assembly }
            .SelectMany(ensamblado => ensamblado.GetTypes())
            .Where(tipo => tipo is { IsClass: true, IsAbstract: false } && puerto.IsAssignableFrom(tipo))
            .ToList();

        almacenes.Should().NotBeEmpty();
        foreach (var almacen in almacenes)
        {
            var mapa = almacen.GetInterfaceMap(puerto);
            mapa.TargetMethods[Array.IndexOf(mapa.InterfaceMethods, metodo)].DeclaringType
                .Should().NotBe(puerto, $"{almacen.Name} tiene que apuntar antes de escribir");
        }
    }
}
