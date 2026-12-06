namespace CaeManager.Infrastructure.Persistence.Seed;

/// <summary>
/// El perfil de la siembra de volumen de Inbound (V10 del diseño de volumen, línea base de B-15): qué se siembra y cuánto, como
/// un plan puro y determinista (sin aleatoriedad, sin reloj, sin base de datos) que <see cref="InboundVolumenSeeder"/> traduce
/// a filas y que los tests fijan por separado.
///
/// <para>
/// <b>Cómo se lee «7 Tenants beneficiarios» en Inbound.</b> El Tenant beneficiario de Inbound es el Tenant TCE; los Tenants TEC
/// aportan los documentos. El perfil es, por tanto, un Tenant TCE con <see cref="Centros"/> Centros de un mismo Cliente
/// empresarial y <see cref="TenantsTec"/> Tenants TEC aportantes cuyas Empresas contratistas se repiten entre Centros (cada
/// Centro tiene dos contratos de acceso, salvo el <see cref="CentroMayor"/>, que los tiene con las siete). Es la lectura que
/// fijó la coordinación el 2026-12-03 y corrige la del diseño, que hereda de Outbound los «Tenants beneficiarios» de un
/// Gestor CAE.
/// </para>
///
/// <para>
/// <b>La lectura, con el consentimiento único (B-09a2).</b> El Tenant TCE lee los documentos de un contrato si el Tenant TEC
/// tiene un consentimiento de lectura sin revocar (C1), no le ha revocado la lectura (C2), el contrato está aceptado y el Tenant
/// TEC ha confirmado al Tenant TCE (C3) y, para los documentos de un Trabajador, este tiene una asignación vigente al contrato y a
/// su Centro que el Tenant TCE ha confirmado (C4; la siembra nace pendiente y la confirma
/// <c>ConfirmacionAsignacionesDemoSeeder</c>). Los documentos de la Empresa propia del Tenant TEC salen en todos sus contratos. Por eso el perfil ya no
/// declara la lectura por contrato, sino por Tenant TEC y por asignación:
/// </para>
/// <list type="bullet">
/// <item>Los siete Tenants TEC consintieron y confirmaron al Tenant TCE; <see cref="TecConConsentimientoRevocado"/> revocó después
/// su consentimiento. Sus evidencias, anteriores a la revocación, se conservan; sus pendientes no salen en la cola (la variación
/// de C1).</item>
/// <item>Cada contrato asigna a sus <see cref="Contrato.Trabajadores"/>: los <see cref="TrabajadoresPorTec"/> del Tenant TEC en el
/// Centro mayor, dos en dos de cada cinco contratos del resto y ninguno en los demás, que solo dan a leer los documentos de la
/// Empresa contratista (la variación de C4).</item>
/// </list>
///
/// <para>
/// <b>El reparto.</b> Cada contrato de acceso es Activo, vinculado y vigente. Cada documento que el Tenant TCE lee o leyó por un
/// contrato (<see cref="Documentos"/>) queda Pendiente (sin evidencia en el contrato), Aceptada o Rechazada. El Centro mayor tiene
/// evidencia de todos los suyos, para que el evaluador de aptitud tenga cientos de Trabajadores que evaluar; en el resto, un
/// 35 % queda Pendiente, un 10 % Rechazada y un 55 % Aceptada. La cola de validación lista los Pendientes de los Tenants TEC con
/// el consentimiento vigente: <see cref="PendientesEnLaCola"/>, unos mil, es el número que la prueba de la cola espera.
/// </para>
/// </summary>
internal static class PerfilVolumenInbound
{
    public const int TenantsTec = 7;
    public const int Centros = 300;
    public const int TrabajadoresPorTec = 40;

    /// <summary>El índice del Centro con más Trabajadores: tiene contrato con las siete Empresas contratistas.</summary>
    public const int CentroMayor = 0;

    /// <summary>Los documentos de cada Trabajador, por el nombre de su tipo en el catálogo de serie.</summary>
    public static readonly IReadOnlyList<string> TiposDeTrabajador = [TipoFormacion, TipoEpi];

    /// <summary>Los documentos de cada Empresa contratista, por el nombre de su tipo en el catálogo de serie.</summary>
    public static readonly IReadOnlyList<string> TiposDeEmpresa = [TipoRnt, TipoSeguridadSocial, TipoHacienda, TipoSeguroRc];

    public const string TipoFormacion = "Formación PRL del puesto";
    public const string TipoEpi = "Entrega de EPI";
    public const string TipoRnt = "RNT";
    public const string TipoSeguridadSocial = "Certificado de estar al corriente con la Seguridad Social";
    public const string TipoHacienda = "Certificado de estar al corriente con Hacienda";
    public const string TipoSeguroRc = "Seguro de Responsabilidad Civil";

    /// <summary>
    /// El Tenant TEC que, tras consentir y confirmar al Tenant TCE, revocó su consentimiento de lectura: el Tenant TCE ya no lee
    /// ninguno de sus contratos, y sus evidencias de antes de la revocación se conservan.
    /// </summary>
    public const int TecConConsentimientoRevocado = TenantsTec - 1;

    /// <summary>La versión del texto del consentimiento que la siembra da por aceptada; el texto legal no vive aquí (B9-1).</summary>
    public const string VersionTextoConsentimiento = "siembra-volumen";

    /// <summary>Si el Tenant TEC tiene hoy el consentimiento de lectura sin revocar (C1).</summary>
    public static bool ConsentimientoVigente(int tec) => tec != TecConConsentimientoRevocado;

    /// <summary>Qué hay en el contrato para un documento leído: sin evidencia (lo que lista la cola si aún se lee) o con ella.</summary>
    public enum Veredicto
    {
        Pendiente = 0,
        Aceptada = 1,
        Rechazada = 2,
    }

    /// <summary>Un contrato de acceso del Centro <paramref name="Centro"/> con la Empresa contratista del Tenant TEC <paramref name="Tec"/>.</summary>
    /// <param name="Trabajadores">
    /// Los índices de los Trabajadores del Tenant TEC con asignación vigente a este contrato y a su Centro (C4); vacío si no
    /// asigna a ninguno, y entonces el contrato solo da a leer los documentos de la Empresa contratista.
    /// </param>
    public sealed record Contrato(int Indice, int Centro, int Tec, IReadOnlyList<int> Trabajadores);

    /// <summary>
    /// Un documento que el Tenant TCE lee o leyó por un contrato. <paramref name="Trabajador"/> es el índice del Trabajador
    /// asignado del Tenant TEC, o nulo en un documento de la Empresa contratista.
    /// </summary>
    public sealed record Documento(int Contrato, int Tec, int? Trabajador, string Tipo, Veredicto Veredicto);

    private static readonly Lazy<IReadOnlyList<Contrato>> ContratosPlan = new(CalcularContratos);
    private static readonly Lazy<IReadOnlyList<Documento>> DocumentosPlan = new(CalcularDocumentos);

    /// <summary>Todos los contratos, en orden de índice: <see cref="Centros"/> Centros, dos contratos cada uno salvo el mayor.</summary>
    public static IReadOnlyList<Contrato> Contratos => ContratosPlan.Value;

    /// <summary>
    /// Los documentos de todos los contratos, en orden de contrato: los cuatro de la Empresa contratista en cada uno y los de cada
    /// Trabajador asignado. Los del Tenant TEC con el consentimiento revocado son los que el Tenant TCE leyó antes de la revocación.
    /// </summary>
    public static IReadOnlyList<Documento> Documentos => DocumentosPlan.Value;

    /// <summary>Si la cola de validación lista el documento: Pendiente y de un Tenant TEC con el consentimiento vigente.</summary>
    public static bool EnLaCola(Documento documento) =>
        documento.Veredicto == Veredicto.Pendiente && ConsentimientoVigente(documento.Tec);

    /// <summary>Lo que la cola de validación de la Gestora CAE tiene que listar con esta siembra.</summary>
    public static int PendientesEnLaCola => Documentos.Count(EnLaCola);

    /// <summary>Los contratos que el Tenant TCE lee hoy: los de los Tenants TEC con el consentimiento vigente.</summary>
    public static int ContratosLeidos => Contratos.Count(c => ConsentimientoVigente(c.Tec));

    /// <summary>Las asignaciones vigentes de Trabajadores a contratos que deja la siembra, en todos los Tenants TEC.</summary>
    public static int Asignaciones => Contratos.Sum(c => c.Trabajadores.Count);

    /// <summary>Los índices de las Empresas contratistas (Tenants TEC) con contrato en el Centro, distintos entre sí.</summary>
    public static IReadOnlyList<int> TecsDelCentro(int centro)
    {
        if (centro == CentroMayor)
            return [.. Enumerable.Range(0, TenantsTec)];

        var primera = centro % TenantsTec;
        var segunda = (centro + 1 + centro / TenantsTec % (TenantsTec - 1)) % TenantsTec;
        return [primera, segunda];
    }

    /// <summary>El comienzo de las Notas de todos los contratos de la siembra, únicas en el Tenant TCE: con ellas se reencuentran.</summary>
    public const string PrefijoDeNotas = "Siembra de volumen de Inbound · contrato ";

    public static string NotasDelContrato(int indice) => $"{PrefijoDeNotas}{indice:D4}";

    public static string NombreDelCentro(int centro) =>
        centro == CentroMayor ? "Terminal de carga de volumen 000" : $"Centro de volumen {centro:D3}";

    public static string CodigoDelCentro(int centro) => $"VOL-{centro:D3}";

    public static string DireccionDelCentro(int centro) => $"Polígono de pruebas {centro:D3}, calle {1 + centro % 9}, 50000 Zaragoza";

    /// <summary>El DNI de un Trabajador del Tenant TEC, a partir del que <see cref="DatosPruebaSeeder.GenerarDniValido"/> da uno válido.</summary>
    public static int SemillaDni(int tec, int trabajador) => 64_000_000 + tec * 100 + trabajador;

    public static int SemillaCifEmpresa(int tec) => 8_400_001 + tec;

    public const int SemillaCifClienteEmpresarial = 8_400_000;

    private static readonly string[] Nombres =
        ["Alba", "Bruno", "Carla", "Daniel", "Elena", "Fermín", "Gloria", "Héctor", "Inés", "Joaquín"];

    private static readonly string[] Apellidos =
        ["Alegre", "Bernad", "Cativiela", "Domínguez", "Escuín", "Fanlo", "Gracia", "Hernando", "Iguácel", "Jordán", "Lacasa", "Mallén"];

    /// <summary>El nombre y los apellidos ficticios del Trabajador, únicos en la práctica por (Tenant TEC, índice).</summary>
    public static (string Nombre, string Apellidos) PersonaDelTrabajador(int tec, int trabajador)
    {
        var n = tec * TrabajadoresPorTec + trabajador;
        return (Nombres[n % Nombres.Length], $"{Apellidos[n / Nombres.Length % Apellidos.Length]} {Apellidos[(n * 7 + 3) % Apellidos.Length]}");
    }

    /// <summary>
    /// Los días de vencimiento de un documento respecto de la fecha de la siembra, entre 40 días vencido y 300 por delante, para que
    /// el evaluador vea de todo: al día, en tolerancia y vencido. Determinista por la semilla; nulo en un documento sin
    /// vencimiento.
    /// </summary>
    public static int? DiasDeVencimiento(string tipo, int semilla)
    {
        if (tipo == TipoEpi)
            return null;

        return (semilla % 5) switch
        {
            0 => -40,
            1 => -5,
            2 => 10,
            3 => 90,
            _ => 300,
        };
    }

    /// <summary>
    /// Los meses hacia atrás desde la fecha de la siembra a los que se emitió el documento, de 3 a 11: siempre antes del
    /// vencimiento más temprano de <see cref="DiasDeVencimiento"/> (40 días vencido).
    /// </summary>
    public static int MesesDeEmision(int semilla) => 3 + semilla % 9;

    private static IReadOnlyList<Contrato> CalcularContratos()
    {
        var contratos = new List<Contrato>();
        for (var centro = 0; centro < Centros; centro++)
            foreach (var tec in TecsDelCentro(centro))
            {
                var indice = contratos.Count;
                IReadOnlyList<int> trabajadores = centro == CentroMayor
                    ? [.. Enumerable.Range(0, TrabajadoresPorTec)]
                    : indice % 5 < 2
                        ? DosTrabajadores(indice)
                        : [];
                contratos.Add(new Contrato(indice, centro, tec, trabajadores));
            }

        return contratos;
    }

    private static int[] DosTrabajadores(int indice)
    {
        var primero = indice * 7 % TrabajadoresPorTec;
        var segundo = (primero + 1 + indice / 5 % (TrabajadoresPorTec - 1)) % TrabajadoresPorTec;
        return [primero, segundo];
    }

    private static IReadOnlyList<Documento> CalcularDocumentos()
    {
        var documentos = new List<Documento>();
        foreach (var contrato in Contratos)
        {
            var k = 0;
            Veredicto Siguiente()
            {
                var semilla = contrato.Indice * 7 + k * 13;
                k++;
                if (contrato.Centro == CentroMayor)
                    return semilla % 10 == 2 ? Veredicto.Rechazada : Veredicto.Aceptada;
                var h = semilla % 20;
                return h < 7 ? Veredicto.Pendiente : h < 9 ? Veredicto.Rechazada : Veredicto.Aceptada;
            }

            foreach (var trabajador in contrato.Trabajadores)
                foreach (var tipo in TiposDeTrabajador)
                    documentos.Add(new Documento(contrato.Indice, contrato.Tec, trabajador, tipo, Siguiente()));

            // Los de la Empresa propia del Tenant TEC salen en todos sus contratos, con o sin Trabajadores asignados.
            foreach (var tipo in TiposDeEmpresa)
                documentos.Add(new Documento(contrato.Indice, contrato.Tec, null, tipo, Siguiente()));
        }

        return documentos;
    }
}
