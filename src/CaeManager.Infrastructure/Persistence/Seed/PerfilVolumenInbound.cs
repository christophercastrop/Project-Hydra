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
/// <b>El reparto.</b> Cada contrato de acceso es Activo, vinculado y vigente. Los que tienen autorización de lectura del Tenant
/// TEC (<see cref="Contrato.ConAutorizacion"/>) autorizan a dos Trabajadores (a los <see cref="TrabajadoresPorTec"/> del Tenant
/// TEC en el Centro mayor) y, en la mitad, también los documentos de la Empresa contratista. Cada documento autorizado queda
/// Pendiente (sin evidencia en el contrato: es lo que lista la cola de validación), Aceptada o Rechazada. El Centro mayor tiene
/// evidencia de todos los suyos, salvo los rechazados, para que el evaluador de aptitud tenga cientos de Trabajadores que
/// evaluar; en el resto, un 70 % queda Pendiente, un 20 % Aceptada y un 10 % Rechazada.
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

    /// <summary>Qué hay en el contrato para un documento autorizado: sin evidencia (lo que lista la cola) o con ella.</summary>
    public enum Veredicto
    {
        Pendiente = 0,
        Aceptada = 1,
        Rechazada = 2,
    }

    /// <summary>Un contrato de acceso del Centro <paramref name="Centro"/> con la Empresa contratista del Tenant TEC <paramref name="Tec"/>.</summary>
    /// <param name="Trabajadores">Los índices de los Trabajadores del Tenant TEC que autoriza; vacío sin autorización.</param>
    public sealed record Contrato(
        int Indice, int Centro, int Tec, bool ConAutorizacion, bool IncluyeDocumentosEmpresa, IReadOnlyList<int> Trabajadores);

    /// <summary>
    /// Un documento autorizado por un contrato. <paramref name="Trabajador"/> es el índice del Trabajador del Tenant TEC, o nulo
    /// en un documento de la Empresa contratista.
    /// </summary>
    public sealed record Documento(int Contrato, int Tec, int? Trabajador, string Tipo, Veredicto Veredicto);

    private static readonly Lazy<IReadOnlyList<Contrato>> ContratosPlan = new(CalcularContratos);
    private static readonly Lazy<IReadOnlyList<Documento>> DocumentosPlan = new(CalcularDocumentos);

    /// <summary>Todos los contratos, en orden de índice: <see cref="Centros"/> Centros, dos contratos cada uno salvo el mayor.</summary>
    public static IReadOnlyList<Contrato> Contratos => ContratosPlan.Value;

    /// <summary>Los documentos autorizados por todos los contratos con autorización, en orden de contrato.</summary>
    public static IReadOnlyList<Documento> Documentos => DocumentosPlan.Value;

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
                var mayor = centro == CentroMayor;
                var conAutorizacion = mayor || indice % 5 < 2;
                var incluyeEmpresa = conAutorizacion && (mayor || indice % 5 == 0);
                IReadOnlyList<int> trabajadores = !conAutorizacion
                    ? []
                    : mayor
                        ? [.. Enumerable.Range(0, TrabajadoresPorTec)]
                        : DosTrabajadores(indice);
                contratos.Add(new Contrato(indice, centro, tec, conAutorizacion, incluyeEmpresa, trabajadores));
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
        foreach (var contrato in Contratos.Where(c => c.ConAutorizacion))
        {
            var k = 0;
            Veredicto Siguiente()
            {
                var h = (contrato.Indice * 7 + k * 13) % 10;
                k++;
                if (contrato.Centro == CentroMayor)
                    return h == 2 ? Veredicto.Rechazada : Veredicto.Aceptada;
                return h < 2 ? Veredicto.Aceptada : h == 2 ? Veredicto.Rechazada : Veredicto.Pendiente;
            }

            foreach (var trabajador in contrato.Trabajadores)
                foreach (var tipo in TiposDeTrabajador)
                    documentos.Add(new Documento(contrato.Indice, contrato.Tec, trabajador, tipo, Siguiente()));

            if (contrato.IncluyeDocumentosEmpresa)
                foreach (var tipo in TiposDeEmpresa)
                    documentos.Add(new Documento(contrato.Indice, contrato.Tec, null, tipo, Siguiente()));
        }

        return documentos;
    }
}
