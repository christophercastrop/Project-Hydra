using System.Globalization;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Importacion;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using ClosedXML.Excel;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using static CaeManager.Infrastructure.Importacion.FilasDeHoja;

namespace CaeManager.Infrastructure.Importacion;

/// <summary>
/// Plantilla combinada de 4 hojas (Clientes, Empresas, Centros,
/// Trabajadores) — a diferencia de ClosedXmlPlantillaClientesService (Fase
/// 7), esta sí recoge CIF y Empresa, así que puede crear Clientes y Centros
/// nuevos de verdad (ver Project-Hydra-Negocio/tecnico/ROADMAP.md, "Fuera de alcance" de Fase 10). Las
/// referencias entre hojas son por nombre (Cliente/Empresa en texto), no
/// por Id — más cómodo de rellenar a mano en Excel — y se resuelven contra
/// la base de datos y contra las propias hojas anteriores del archivo.
///
/// Invariante «nada se descarta en silencio» (Project-Hydra-Negocio/tecnico/IMPORTACION.md § 3 bis, DCR-12
/// B; auditada en REC-129): las cuatro hojas saltan sin registrar nada solo
/// la fila de ejemplo que <see cref="GenerarPlantilla"/> escribe con el
/// marcador <c>EJEMPLO</c> — legítimo y silencioso a propósito, verificado
/// por test en cada hoja. "Contrato vigente hasta" (Centros) y "Fecha de
/// nacimiento" (Trabajadores) son datos opcionales de una fila que sí se
/// importa: si la celda está vacía, la fila se crea sin ese dato, legítimo y
/// silencioso; si trae un valor que no se pudo interpretar, la fila se crea
/// igual (éxito parcial, DCR-12 B) pero la pérdida del dato concreto queda
/// en <see cref="PlanImportacionCombinadaDto.Advertencias"/> nombrando el
/// valor bruto (antes ambas colapsaban el estado ilegible en <c>null</c>
/// igual que el vacío, sin ningún registro).
/// Advertencia y no Omitido porque la fila sí entra: Omitidos es lo que no se
/// importó (la interfaz lo rotula "se omitirán"), mismo criterio que la hoja
/// Empresas con una asociación a cliente inexistente.
///
/// Una fila en blanco se salta y la lectura sigue; una fila con datos y sin nombre se omite con su motivo. Ninguna de las
/// dos termina la hoja.
///
/// Un campo que no cabe en su columna omite solo su fila, con el nombre del campo en el motivo: el guardado es uno para
/// todo el archivo y una sola fila así impediría importar las demás.
/// </summary>
public class ClosedXmlPlantillaCombinadaService(ICentrosQueryContext centrosContext, IEmpresasQueryContext empresasContext, ITrabajadoresQueryContext trabajadoresContext, ILimiteEmpresaPropia limiteEmpresaPropia, IOptions<OpcionesLimitesImportacion>? limites = null) : IPlantillaCombinadaService
{
    private const string HojaClientes = "Clientes";
    private const string HojaEmpresas = "Empresas";
    private const string HojaCentros = "Centros";
    private const string HojaTrabajadores = "Trabajadores";
    private const int FilaCabecera = 1;
    private const int PrimeraFilaDatos = 2;
    private const string MarcadorEjemplo = "EJEMPLO";
    private const char SeparadorLista = ';';

    // Las columnas de cada hoja, tal como las escribe GenerarPlantilla.
    private static readonly string[] RotulosClientes = ["Razón social", "CIF", "Crítico (C/N)", ColumnasAltaContraparte.Cnae, ColumnasAltaContraparte.OrganizacionSpa];
    private static readonly string[] RotulosEmpresas = ["Razón social", "Clientes asociados (separados por ;)"];
    private static readonly string[] RotulosCentros =
        ["Nombre", "Cliente", "Empresa", "Código", "Dirección", "Contacto", "Contrato vigente hasta"];
    private static readonly string[] RotulosTrabajadores =
        ["Nombre", "Apellidos", "DNI", "Empresa", "Fecha de nacimiento", "Email"];
    private static readonly int[] ColumnasClientes = [1, 2, 3, 4, 5];
    private static readonly int[] ColumnasEmpresas = [1, 2];
    private static readonly int[] ColumnasCentros = [1, 2, 3, 4, 5, 6, 7];
    private static readonly int[] ColumnasTrabajadores = [1, 2, 3, 4, 5, 6];

    private const string AvisoNoSeCierraNada = "Con «Reemplazar» no se cierra ninguna asociación de esta Empresa.";

    /// <summary>
    /// Separador interno para componer una clave única (Cliente+Centro) al
    /// comparar contra la base de datos y contra el propio archivo — un
    /// carácter de control que nunca puede aparecer en un nombre real,
    /// evita colisiones que sí podría dar una simple concatenación
    /// ("AB"+"C" == "A"+"BC").
    /// </summary>
    private const string ClaveSeparador = "";

    public byte[] GenerarPlantilla()
    {
        using var libro = new XLWorkbook();

        var hojaClientes = libro.Worksheets.Add(HojaClientes);
        EscribirRotulos(hojaClientes, RotulosClientes);
        hojaClientes.Row(FilaCabecera).Style.Font.Bold = true;
        hojaClientes.Cell(PrimeraFilaDatos, 1).Value = "EJEMPLO — Borra esta fila antes de importar";
        hojaClientes.Cell(PrimeraFilaDatos, 2).Value = "B12345674";
        hojaClientes.Cell(PrimeraFilaDatos, 3).Value = "N";
        hojaClientes.Column(4).Style.NumberFormat.Format = "@";
        hojaClientes.Cell(PrimeraFilaDatos, 4).Value = "43.21";
        hojaClientes.Cell(PrimeraFilaDatos, 5).Value = DatosAltaContraparte.SinSpa;
        hojaClientes.Columns().AdjustToContents();

        var hojaEmpresas = libro.Worksheets.Add(HojaEmpresas);
        EscribirRotulos(hojaEmpresas, RotulosEmpresas);
        hojaEmpresas.Row(FilaCabecera).Style.Font.Bold = true;
        hojaEmpresas.Cell(PrimeraFilaDatos, 1).Value = "EJEMPLO — Borra esta fila antes de importar";
        hojaEmpresas.Cell(PrimeraFilaDatos, 2).Value = "Cliente Ejemplo S.A.;Otro Cliente S.L.";
        hojaEmpresas.Columns().AdjustToContents();

        var hojaCentros = libro.Worksheets.Add(HojaCentros);
        EscribirRotulos(hojaCentros, RotulosCentros);
        hojaCentros.Row(FilaCabecera).Style.Font.Bold = true;
        hojaCentros.Cell(PrimeraFilaDatos, 1).Value = "EJEMPLO — Borra esta fila antes de importar";
        hojaCentros.Cell(PrimeraFilaDatos, 2).Value = "Cliente Ejemplo S.A.";
        hojaCentros.Cell(PrimeraFilaDatos, 3).Value = "Empresa Ejemplo S.L.";
        hojaCentros.Columns().AdjustToContents();

        var hojaTrabajadores = libro.Worksheets.Add(HojaTrabajadores);
        EscribirRotulos(hojaTrabajadores, RotulosTrabajadores);
        hojaTrabajadores.Row(FilaCabecera).Style.Font.Bold = true;
        hojaTrabajadores.Cell(PrimeraFilaDatos, 1).Value = "EJEMPLO — Borra esta fila antes de importar";
        hojaTrabajadores.Cell(PrimeraFilaDatos, 3).Value = "12345678Z";
        hojaTrabajadores.Cell(PrimeraFilaDatos, 4).Value = "Empresa Ejemplo S.L.";
        hojaTrabajadores.Columns().AdjustToContents();

        using var stream = new MemoryStream();
        libro.SaveAs(stream);
        return stream.ToArray();
    }

    private static string ClaveDeCentro(Guid idDelCliente, string nombre) => idDelCliente.ToString("N") + ClaveSeparador + nombre;

    private static void EscribirRotulos(IXLWorksheet hoja, string[] rotulos)
    {
        for (var i = 0; i < rotulos.Length; i++) hoja.Cell(FilaCabecera, i + 1).Value = rotulos[i];
    }

    /// <summary>
    /// Las columnas se leen por posición: si un rótulo no está en la suya, no se lee la hoja. Leída igualmente, un dato
    /// caería en otro campo y una celda «Clientes asociados» vacía por el desplazamiento cerraría, con «Reemplazar», todas
    /// las Relaciones Empresariales de la Empresa. No cuentan mayúsculas, tildes ni la aclaración entre paréntesis,
    /// y puede faltar una columna opcional (las que siguen a las <paramref name="obligatorias"/> primeras) si está vacía.
    /// Una hoja vacía no tiene nada que perder y no se avisa; si solo trae la primera fila, puede ser un dato sin su cabecera.
    /// </summary>
    private static bool RotulosEnSuSitio(
        IXLWorksheet hoja, string nombre, string[] rotulos, int obligatorias, List<ItemImportacionDto> omitidos)
    {
        if (!hoja.CellsUsed(XLCellsUsedOptions.Contents).Any()) return true;

        var leidos = hoja.Row(FilaCabecera).CellsUsed(XLCellsUsedOptions.Contents)
            .ToDictionary(c => c.Address.ColumnNumber, c => SinAclaracion(TextoCelda(c) ?? ""));
        var malColocados = rotulos.Where((rotulo, i) =>
        {
            var leido = leidos.GetValueOrDefault(i + 1, "");
            if (EsElRotulo(leido, rotulo)) return false;
            var faltaVacia = i >= obligatorias && leido.Length == 0
                && !leidos.Values.Any(l => EsElRotulo(l, rotulo)) && hoja.Column(i + 1).CellsUsed(XLCellsUsedOptions.Contents).All(c => TextoCelda(c) is null);
            return !faltaVacia;
        }).ToList();
        if (malColocados.Count == 0) return true;

        omitidos.Add(new ItemImportacionDto(nombre, FilaCabecera, "Hoja completa",
            $"La hoja \"{nombre}\" no se ha leído: estas columnas no están donde las pone la plantilla ({string.Join(", ", malColocados)}). " +
            "Descarga la plantilla, copia en ella los datos sin mover las columnas y vuelve a analizar el archivo."));
        return false;
    }

    private static bool EsElRotulo(string leido, string rotulo) =>
        string.Compare(leido, SinAclaracion(rotulo), CultureInfo.InvariantCulture, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) == 0;

    private static string SinAclaracion(string rotulo) => rotulo.Split('(')[0].Trim().TrimEnd('*').TrimEnd();

    public async Task<PlanImportacionCombinadaDto> AnalizarAsync(
        Stream archivo, ExistentesEnAmbito? ambito, CancellationToken cancellationToken = default,
        CatalogoIdentidadesEmpresa? identidades = null)
    {
        // S-C-4: un .xlsx es un .zip; se inspecciona antes de que ClosedXML lo cargue entero.
        InspectorXlsxSeguro.Verificar(archivo, limites?.Value);

        // F3b — Empresas, no la tabla legacy Clientes: la unicidad de Cif y
        // RazonSocial ya es global sobre esa tabla, así que comprobar aquí
        // contra Empresas es lo que de verdad evita el 23505 al guardar.
        var clientesExistentes = await empresasContext.Empresas.ToListAsync(cancellationToken);
        var cifsExistentes = new HashSet<string>(
            clientesExistentes.Where(c => c.Cif is not null && (ambito is null || ambito.Cif(c.Cif))).Select(c => c.Cif!), StringComparer.OrdinalIgnoreCase);
        // La hoja "Centros" referencia un Cliente por razón social, y la
        // escritura resuelve ese nombre contra Clientes empresariales reales
        // (EjecutarImportacionCombinadaCommand siembra clientesIdPorRazonSocial
        // con este mismo discriminador, EsCritico != null, más los que la hoja
        // "Clientes" cree en esa misma ejecución). Si este conjunto incluyera
        // cualquier Empresa por nombre, una fila de Centros que referencia una
        // Subcontrata homónima pasaría el análisis como "cliente encontrado"
        // y se omitiría igualmente al confirmar — el mismo desajuste
        // análisis/escritura que la Plantilla de Clientes.
        // Dentro del ámbito se filtra por Id: que haya fuera otro Cliente que se llame igual no puede cambiar lo que se ve.
        var clientesEmpresariales = clientesExistentes.Where(c => c.EsCritico != null).ToDictionary(c => c.Id, c => c.RazonSocial);
        var clientesVisibles = clientesEmpresariales.Where(c => ambito is null || ambito.IdsDeClientes.Contains(c.Key)).ToList();
        var nombresClientesDisponibles = new HashSet<string>(clientesVisibles.Select(c => c.Value), StringComparer.OrdinalIgnoreCase);

        var empresasExistentes = (await empresasContext.Empresas.Select(e => new { e.Id, e.RazonSocial }).ToListAsync(cancellationToken))
            .Where(e => ambito is null || (ambito.IdsDeEmpresas.Contains(e.Id) && ambito.Empresa(e.RazonSocial)))
            .ToLookup(e => e.RazonSocial, e => e.Id, StringComparer.OrdinalIgnoreCase);
        var nombresEmpresasExistentes = new HashSet<string>(empresasExistentes.Select(e => e.Key), StringComparer.OrdinalIgnoreCase);
        var nombresEmpresasDisponibles = new HashSet<string>(nombresEmpresasExistentes, StringComparer.OrdinalIgnoreCase);

        var centrosExistentes = (await centrosContext.Centros.ConSuClienteEmpresarial(empresasContext.Empresas)
                .ToListAsync(cancellationToken))
            .Where(c => ambito is null || (ambito.IdsDeCentros.Contains(c.CentroId)
                && ambito.IdsDeClientes.Contains(c.ClienteEmpresarialId)
                && ambito.Centro(c.RazonSocialClienteEmpresarial, c.NombreCentro)))
            .ToLookup(c => ClaveDeCentro(c.ClienteEmpresarialId, c.NombreCentro), c => c.CentroId, StringComparer.OrdinalIgnoreCase);

        var dnisExistentes = (await trabajadoresContext.Trabajadores.Where(t => t.Dni != null)
                .Select(t => new { t.Id, Dni = t.Dni! }).ToListAsync(cancellationToken))
            .Where(t => ambito is null || (ambito.IdsDeTrabajadores.Contains(t.Id) && ambito.Dni(t.Dni)))
            .ToLookup(t => t.Dni, t => t.Id, StringComparer.OrdinalIgnoreCase);

        using var libro = new XLWorkbook(archivo);

        var advertencias = new List<ItemImportacionDto>();
        var omitidos = new List<ItemImportacionDto>();

        // Las Relaciones Empresariales que «Reemplazar» cerraría, con el mismo criterio que la escritura (de Empresa propia a
        // Cliente empresarial): con otra que no esté en esta lista, la escritura para.
        var relacionesExistentes = (await (
                from r in empresasContext.RelacionesEmpresariales
                where r.VigenciaHasta == null
                join p in empresasContext.Empresas on r.ProveedoraId equals p.Id
                join c in empresasContext.Empresas on r.ClienteId equals c.Id
                where p.EsPropia
                select new { Empresa = p.RazonSocial, IdDelCliente = c.Id })
            .ToListAsync(cancellationToken))
            .Where(r => clientesEmpresariales.ContainsKey(r.IdDelCliente)
                && (ambito is null || (ambito.Empresa(r.Empresa) && ambito.IdsDeClientes.Contains(r.IdDelCliente))))
            .ToLookup(r => r.Empresa, r => r.IdDelCliente, StringComparer.OrdinalIgnoreCase);

        // Cada análisis es su propia operación: el Id viaja en el plan hasta confirmar (ver PlanImportacionCombinadaDto).
        var operacionId = Guid.NewGuid();

        var clientesOmitidos = new List<ClienteOmitidoDto>();
        // Una Empresa ya conocida por CIF puede incorporarse por primera vez como Cliente empresarial.
        // Aplicamos el mismo recorte de visibilidad que al calcular YaExiste.
        var cifsConCliente = clientesExistentes
            .Where(c => c.Cif is not null && cifsExistentes.Contains(c.Cif) && clientesEmpresariales.ContainsKey(c.Id)
                && (ambito is null || ambito.IdsDeClientes.Contains(c.Id)))
            .Select(c => c.Cif!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (AnalizarClientes(libro, cifsExistentes, cifsConCliente, omitidos, clientesOmitidos) is not { } clientes)
        {
            // Sin los CIF de esa hoja, las demás se resolverían solo por nombre: un Cliente que solo está en ella se daría de alta
            // como Empresa propia.
            foreach (var otra in new[] { HojaEmpresas, HojaCentros, HojaTrabajadores })
                omitidos.Add(new ItemImportacionDto(otra, 0, "Hoja completa", "No se ha leído porque la hoja \"Clientes\" tiene columnas fuera de su sitio."));
            return new PlanImportacionCombinadaDto(operacionId, [], [], [], [], advertencias, omitidos);
        }

        foreach (var c in clientes) nombresClientesDisponibles.Add(c.RazonSocial);

        // A qué Cliente existente lleva cada nombre, como en la escritura: el que declara la hoja Clientes, al de su CIF (aunque en
        // el sistema se llame de otra forma, o su nombre solo cambie en mayúsculas del de otro); los demás, por la razón social.
        var idsPorCif = clientesExistentes.Where(c => c.Cif is not null && cifsExistentes.Contains(c.Cif))
            .ToDictionary(c => c.Cif!, c => c.Id, StringComparer.OrdinalIgnoreCase);
        var declarados = clientes.ToLookup(c => c.RazonSocial, StringComparer.OrdinalIgnoreCase);
        var porRazonSocial = clientesVisibles.ToLookup(c => c.Value, c => c.Key, StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<Guid> IdsDelCliente(string nombre) => declarados[nombre].LastOrDefault() is { } declarado
            ? (idsPorCif.TryGetValue(declarado.Cif, out var id) ? [id] : [])
            : [.. porRazonSocial[nombre]];

        // Las filas de Empresas con el nombre de una fila de Clientes no crean Empresa propia: no gastan el límite.
        var nombresDeLaHojaClientes = new HashSet<string>(
            clientes.Select(c => c.RazonSocial).Concat(clientesOmitidos.Select(c => c.RazonSocial)), StringComparer.OrdinalIgnoreCase);
        // Las que el análisis deja fuera (límite o razón social ocupada): sus Centros y Trabajadores lo dicen así.
        var noSeCrearan = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fueraPorElLimite = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var empresas = await AnalizarEmpresas(
            identidades, noSeCrearan, fueraPorElLimite, libro, nombresEmpresasExistentes, nombresDeLaHojaClientes, nombresClientesDisponibles, relacionesExistentes,
            advertencias, omitidos, cancellationToken);
        foreach (var e in empresas) nombresEmpresasDisponibles.Add(e.RazonSocial);

        var centros = AnalizarCentros(noSeCrearan,
            libro, nombresClientesDisponibles, IdsDelCliente, nombresEmpresasDisponibles, centrosExistentes, advertencias, omitidos);
        var trabajadores = AnalizarTrabajadores(noSeCrearan, libro, nombresEmpresasDisponibles, dnisExistentes, advertencias, omitidos);

        // Los nombres que la escritura resolverá por el sistema, con el Cliente al que llevan ahora (Guid.Empty si hay varios).
        var citados = empresas.SelectMany(e => e.ClientesAsociados).Concat(centros.Select(c => c.RazonSocialCliente))
            .Where(nombre => !declarados.Contains(nombre) && IdsDelCliente(nombre).Count > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(nombre => nombre, nombre => IdsDelCliente(nombre) is [var unico] ? unico : Guid.Empty, StringComparer.OrdinalIgnoreCase);

        // Las mismas lecturas determinan tanto YaExiste como la identidad que se podrá reemplazar.
        static Guid IdUnico(IEnumerable<Guid> ids) => ids.Take(2).ToArray() is [var id] ? id : Guid.Empty;

        return new PlanImportacionCombinadaDto(operacionId, clientes, empresas, centros, trabajadores, advertencias, omitidos, clientesOmitidos, citados, LimiteEmpresaRechazado: fueraPorElLimite.Count > 0)
        {
            ClientesAlAnalizar = clientes.Where(c => c.YaExiste).ToDictionary(c => c.Fila, c => idsPorCif.GetValueOrDefault(c.Cif)),
            EmpresasAlAnalizar = empresas.Where(e => e.YaExiste).ToDictionary(e => e.Fila, e => IdUnico(empresasExistentes[e.RazonSocial])),
            CentrosAlAnalizar = centros.Where(c => c.YaExiste).ToDictionary(c => c.Fila,
                c => IdUnico(IdsDelCliente(c.RazonSocialCliente).SelectMany(id => centrosExistentes[ClaveDeCentro(id, c.Nombre)]))),
            TrabajadoresAlAnalizar = trabajadores.Where(t => t.YaExiste).ToDictionary(t => t.Fila, t => IdUnico(dnisExistentes[t.Dni])),
            EmpleadorasAlAnalizar = trabajadores.Where(t => empresasExistentes.Contains(t.RazonSocialEmpresa))
                .ToDictionary(t => t.Fila, t => IdUnico(empresasExistentes[t.RazonSocialEmpresa])),
        };
    }

    /// <returns><c>null</c> si la hoja está pero sus columnas no están en su sitio.</returns>
    private static List<ClienteImportadoDto>? AnalizarClientes(
        XLWorkbook libro, HashSet<string> cifsExistentes, HashSet<string> cifsConCliente,
        List<ItemImportacionDto> omitidos, List<ClienteOmitidoDto> clientesOmitidos)
    {
        var resultado = new List<ClienteImportadoDto>();

        if (!libro.Worksheets.TryGetWorksheet(HojaClientes, out var hoja))
        {
            omitidos.Add(new ItemImportacionDto(HojaClientes, 0, "Hoja completa", "No se encontró la hoja \"Clientes\" en el archivo."));
            return resultado;
        }

        if (!RotulosEnSuSitio(hoja, HojaClientes, RotulosClientes, obligatorias: 3, omitidos)) return null;

        var cifsVistos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var fila in ConContenido(hoja, PrimeraFilaDatos, ColumnasClientes))
        {
            var razonSocial = TextoCelda(hoja.Cell(fila, 1));
            if (razonSocial is null)
            {
                omitidos.Add(new ItemImportacionDto(HojaClientes, fila, Texto(hoja, fila, ColumnasClientes), "Falta la razón social."));
                continue;
            }

            if (razonSocial.StartsWith(MarcadorEjemplo, StringComparison.OrdinalIgnoreCase)) continue;

            var cif = TextoCelda(hoja.Cell(fila, 2))?.Trim().ToUpperInvariant();

            if (string.IsNullOrWhiteSpace(cif))
            {
                omitidos.Add(new ItemImportacionDto(HojaClientes, fila, razonSocial, "Falta la identificación fiscal."));
                continue;
            }

            // Mismo criterio que el alta por pantalla (Empresa.EstablecerCif):
            // CIF de empresa, o DNI o NIE si la contraparte es un autónomo.
            if (!ValidadorIdentificacion.EsIdentificacionFiscalValida(cif))
            {
                omitidos.Add(new ItemImportacionDto(
                    HojaClientes, fila, razonSocial,
                    $"La identificación fiscal \"{cif}\" no es válida (CIF, DNI o NIE)."));
                continue;
            }

            if (CampoDemasiadoLargo(("Razón social", razonSocial, Empresa.LongitudMaximaRazonSocial)) is { } largo)
            {
                omitidos.Add(new ItemImportacionDto(HojaClientes, fila, Resumir(razonSocial), largo));
                continue;
            }

            var critico = TextoCelda(hoja.Cell(fila, 3))?.ToUpperInvariant();
            if (critico is not ("C" or "N"))
            {
                omitidos.Add(new ItemImportacionDto(HojaClientes, fila, razonSocial, MotivosDeOmision.CriticoNoValido));
                clientesOmitidos.Add(new ClienteOmitidoDto(razonSocial, cif));
                continue;
            }

            var yaExiste = cifsExistentes.Contains(cif);
            var cnae = TextoCelda(hoja.Cell(fila, 4));
            var organizacionSpa = TextoCelda(hoja.Cell(fila, 5));
            if (!cifsConCliente.Contains(cif) && DatosAltaContraparte.ErrorDeAlta(cnae, organizacionSpa) is { } motivo)
            {
                omitidos.Add(new ItemImportacionDto(HojaClientes, fila, razonSocial, motivo));
                clientesOmitidos.Add(new ClienteOmitidoDto(razonSocial, cif));
                continue;
            }

            if (!cifsVistos.Add(cif))
            {
                omitidos.Add(new ItemImportacionDto(HojaClientes, fila, razonSocial, "Identificación fiscal duplicada dentro del propio archivo."));
                clientesOmitidos.Add(new ClienteOmitidoDto(razonSocial, cif));
                continue;
            }

            resultado.Add(new ClienteImportadoDto(razonSocial, cif, critico == "C", yaExiste, fila, cnae, organizacionSpa));
        }

        return resultado;
    }

    private async Task<List<EmpresaCombinadaImportadaDto>> AnalizarEmpresas(
        CatalogoIdentidadesEmpresa? identidades,
        HashSet<string> noSeCrearan,
        HashSet<string> fueraPorElLimite,
        XLWorkbook libro,
        HashSet<string> nombresEmpresasExistentes,
        HashSet<string> nombresDeLaHojaClientes,
        HashSet<string> nombresClientesDisponibles,
        ILookup<string, Guid> relacionesExistentes,
        List<ItemImportacionDto> advertencias,
        List<ItemImportacionDto> omitidos,
        CancellationToken cancellationToken)
    {
        var resultado = new List<EmpresaCombinadaImportadaDto>();

        if (!libro.Worksheets.TryGetWorksheet(HojaEmpresas, out var hoja))
        {
            omitidos.Add(new ItemImportacionDto(HojaEmpresas, 0, "Hoja completa", "No se encontró la hoja \"Empresas\" en el archivo."));
            return resultado;
        }

        if (!RotulosEnSuSitio(hoja, HojaEmpresas, RotulosEmpresas, obligatorias: 2, omitidos)) return resultado;

        // Por cada Empresa ya leída, los Clientes de su fila y los que el archivo cita sin que se asocien (ClientesDescartados).
        var vistas = new Dictionary<string, (List<string> Asociados, List<string> Descartados)>(StringComparer.OrdinalIgnoreCase);

        // La última Empresa nombrada en la hoja, si se leyó: la de una fila de continuación, que solo trae Clientes.
        string? empresaAnterior = null;

        var enSusColumnas = ConContenido(hoja, PrimeraFilaDatos, ColumnasEmpresas).ToHashSet();
        string? avisadaPorFilasDeFuera = null;

        var propiasNuevas = 0;

        foreach (var fila in hoja.RowsUsed(XLCellsUsedOptions.Contents).Select(f => f.RowNumber()).Where(f => f >= PrimeraFilaDatos).Order())
        {
            // Lo que cae fuera de las columnas de la plantilla no se lee, pero puede ser un Cliente corrido de columna o puesto
            // en una añadida: no cuenta como quitado.
            var fueraDeColumnas = hoja.Row(fila).CellsUsed(XLCellsUsedOptions.Contents)
                .Where(c => c.Address.ColumnNumber > ColumnasEmpresas.Length)
                .Select(TextoCelda).OfType<string>().Select(Resumir).ToList();
            // En una celda combinada, Excel enseña el valor en todas las filas y lo guarda solo en la primera: en las demás se lee
            // vacía. Sus Clientes no se asocian, pero tampoco cuentan como quitados.
            var celdaClientes = hoja.Cell(fila, 2);
            var deCeldaCombinada = celdaClientes.MergedRange() is { } rango && !rango.FirstCell().Address.Equals(celdaClientes.Address)
                ? EnLista(TextoCelda(rango.FirstCell()))
                : [];
            List<string> citados = [.. EnLista(TextoCelda(celdaClientes)), .. deCeldaCombinada, .. fueraDeColumnas];

            // Una fila que solo trae algo fuera de las columnas también puede ser de la Empresa de arriba. Un aviso por Empresa:
            // puede ser una fórmula arrastrada muchas filas.
            if (!enSusColumnas.Contains(fila))
            {
                if (empresaAnterior is not null && AnotarDescartados(vistas[empresaAnterior], citados).Count > 0
                    && avisadaPorFilasDeFuera != empresaAnterior)
                {
                    avisadaPorFilasDeFuera = empresaAnterior;
                    advertencias.Add(new ItemImportacionDto(HojaEmpresas, fila, empresaAnterior,
                        $"Hay filas debajo de esta Empresa con datos solo fuera de las columnas de la plantilla, que no se leen. {AvisoNoSeCierraNada}"));
                }
                continue;
            }

            var razonSocial = TextoCelda(hoja.Cell(fila, 1));
            if (razonSocial is null)
            {
                // Puede ser la continuación de la Empresa de arriba (celdas combinadas): sus Clientes no cuentan como quitados.
                var deLaAnterior = empresaAnterior is null ? [] : AnotarDescartados(vistas[empresaAnterior], citados);
                omitidos.Add(new ItemImportacionDto(HojaEmpresas, fila, Texto(hoja, fila, ColumnasEmpresas),
                    "Falta la razón social." + (deLaAnterior.Count == 0
                        ? ""
                        : $" Puede ser la continuación de «{empresaAnterior}»: sus Clientes no se asocian y, con «Reemplazar», " +
                          "no se cierra ninguna asociación de esa Empresa.")));
                continue;
            }

            empresaAnterior = null;

            if (razonSocial.StartsWith(MarcadorEjemplo, StringComparison.OrdinalIgnoreCase)) continue;

            if (CampoDemasiadoLargo(("Razón social", razonSocial, Empresa.LongitudMaximaRazonSocial)) is { } largo)
            {
                omitidos.Add(new ItemImportacionDto(HojaEmpresas, fila, Resumir(razonSocial), largo));
                continue;
            }

            empresaAnterior = razonSocial;

            if (vistas.TryGetValue(razonSocial, out var primera))
            {
                // La fila no se importa, pero lo que cita sigue en el archivo: sus Clientes no cuentan como quitados.
                // Se anotan sin mirar si existen, que es lo que el motivo no debe revelar.
                var soloEnEsta = AnotarDescartados(primera, citados);
                omitidos.Add(new ItemImportacionDto(HojaEmpresas, fila, razonSocial,
                    "Razón social duplicada dentro del propio archivo." + (soloEnEsta.Count == 0
                        ? ""
                        : $" Los Clientes que solo cita esta fila no se asocian ({string.Join("; ", soloEnEsta)}). {AvisoNoSeCierraNada}")));
                continue;
            }

            var yaExiste = nombresEmpresasExistentes.Contains(razonSocial);

            // La misma regla que aplica la escritura (D-P11), preguntada a la misma pieza: sin esto la vista previa promete
            // la Empresa, sus Centros y sus Trabajadores, y la confirmación los omite.
            if (!yaExiste && !nombresDeLaHojaClientes.Contains(razonSocial))
            {
                if (identidades?.ComprobarRazonSocial(razonSocial) is { } ocupada)
                {
                    noSeCrearan.Add(razonSocial);
                    omitidos.Add(new ItemImportacionDto(HojaEmpresas, fila, razonSocial, ocupada.Mensaje));
                    empresaAnterior = null;
                    continue;
                }

                if (await limiteEmpresaPropia.ComprobarAltaAsync(propiasNuevas, esIntento: false, cancellationToken) is { } limite)
                {
                    fueraPorElLimite.Add(razonSocial);
                    noSeCrearan.Add(razonSocial);
                    omitidos.Add(new ItemImportacionDto(HojaEmpresas, fila, razonSocial, limite.Mensaje));
                    empresaAnterior = null;
                    continue;
                }

                propiasNuevas++;
            }

            var clientesAsociados = new List<string>();
            var clientesDescartados = new List<string>();

            foreach (var nombreCliente in citados.SkipLast(deCeldaCombinada.Length + fueraDeColumnas.Count))
            {
                if (nombresClientesDisponibles.Contains(nombreCliente))
                {
                    clientesAsociados.Add(nombreCliente);
                    continue;
                }

                // Con autoridad acotada «no se encontró» abarca también lo que queda fuera del ámbito: mismo aviso y mismo efecto.
                clientesDescartados.Add(nombreCliente);
                advertencias.Add(new ItemImportacionDto(
                    HojaEmpresas, fila, $"{razonSocial} — {nombreCliente}",
                    $"No se encontró el Cliente \"{nombreCliente}\" (ni en el sistema ni en la hoja Clientes de este archivo) — se omitió esta asociación."
                        + (yaExiste ? $" {AvisoNoSeCierraNada}" : "")));
            }

            if (deCeldaCombinada.Length > 0)
            {
                clientesDescartados.AddRange(deCeldaCombinada);
                advertencias.Add(new ItemImportacionDto(HojaEmpresas, fila, razonSocial,
                    $"La celda de sus Clientes está combinada con otra y solo se lee en la primera ({string.Join("; ", deCeldaCombinada)}): escríbelos en su fila."
                        + (yaExiste ? $" {AvisoNoSeCierraNada}" : "")));
            }

            if (fueraDeColumnas.Count > 0)
            {
                clientesDescartados.AddRange(fueraDeColumnas);
                advertencias.Add(new ItemImportacionDto(HojaEmpresas, fila, razonSocial,
                    $"Hay datos fuera de las columnas de la plantilla, que no se leen ({string.Join("; ", fueraDeColumnas)})."
                        + (yaExiste ? $" {AvisoNoSeCierraNada}" : "")));
            }

            vistas[razonSocial] = (clientesAsociados, clientesDescartados);
            resultado.Add(new EmpresaCombinadaImportadaDto(razonSocial, clientesAsociados, yaExiste, fila, clientesDescartados,
                [.. relacionesExistentes[razonSocial].Distinct()]));
        }

        return resultado;
    }

    private static string[] EnLista(string? texto) =>
        (texto ?? "").Split(SeparadorLista, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static string MotivoSinEmpresa(string empresa, HashSet<string> noSeCrearan) =>
        noSeCrearan.Contains(empresa)
            ? $"La empresa \"{empresa}\" no se va a crear (ver la hoja Empresas)."
            : $"No se encontró la empresa \"{empresa}\" (ni en el sistema ni en la hoja Empresas de este archivo).";

    private static List<CentroImportadoDto> AnalizarCentros(
        HashSet<string> noSeCrearan,
        XLWorkbook libro,
        HashSet<string> nombresClientesDisponibles,
        Func<string, IReadOnlyList<Guid>> idsDelCliente,
        HashSet<string> nombresEmpresasDisponibles,
        ILookup<string, Guid> centrosExistentes,
        List<ItemImportacionDto> advertencias,
        List<ItemImportacionDto> omitidos)
    {
        var resultado = new List<CentroImportadoDto>();

        if (!libro.Worksheets.TryGetWorksheet(HojaCentros, out var hoja))
        {
            omitidos.Add(new ItemImportacionDto(HojaCentros, 0, "Hoja completa", "No se encontró la hoja \"Centros\" en el archivo."));
            return resultado;
        }

        if (!RotulosEnSuSitio(hoja, HojaCentros, RotulosCentros, obligatorias: 3, omitidos)) return resultado;

        var clavesVistas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var fila in ConContenido(hoja, PrimeraFilaDatos, ColumnasCentros))
        {
            var nombre = TextoCelda(hoja.Cell(fila, 1));
            if (nombre is null)
            {
                omitidos.Add(new ItemImportacionDto(HojaCentros, fila, Texto(hoja, fila, ColumnasCentros), "Falta el nombre."));
                continue;
            }

            if (nombre.StartsWith(MarcadorEjemplo, StringComparison.OrdinalIgnoreCase)) continue;

            var cliente = TextoCelda(hoja.Cell(fila, 2));
            var empresa = TextoCelda(hoja.Cell(fila, 3));

            if (string.IsNullOrWhiteSpace(cliente) || string.IsNullOrWhiteSpace(empresa))
            {
                omitidos.Add(new ItemImportacionDto(HojaCentros, fila, nombre, "Faltan datos obligatorios (cliente o empresa)."));
                continue;
            }

            var codigoCentro = TextoCelda(hoja.Cell(fila, 4));
            var direccion = TextoCelda(hoja.Cell(fila, 5));
            var contacto = TextoCelda(hoja.Cell(fila, 6));

            if (CampoDemasiadoLargo(
                ("Nombre", nombre, Centro.LongitudMaximaNombre), ("Código", codigoCentro, Centro.LongitudMaximaCodigo),
                ("Dirección", direccion, Centro.LongitudMaximaDireccion), ("Contacto", contacto, Centro.LongitudMaximaContacto)) is { } largo)
            {
                omitidos.Add(new ItemImportacionDto(HojaCentros, fila, Resumir(nombre), largo));
                continue;
            }

            if (!nombresClientesDisponibles.Contains(cliente))
            {
                omitidos.Add(new ItemImportacionDto(
                    HojaCentros, fila, nombre, $"No se encontró el Cliente \"{cliente}\" (ni en el sistema ni en la hoja Clientes de este archivo)."));
                continue;
            }

            if (!nombresEmpresasDisponibles.Contains(empresa))
            {
                omitidos.Add(new ItemImportacionDto(
                    HojaCentros, fila, nombre, MotivoSinEmpresa(empresa, noSeCrearan)));
                continue;
            }

            var idsDeEsteCliente = idsDelCliente(cliente);
            if (!clavesVistas.Add(idsDeEsteCliente is [var unico] ? ClaveDeCentro(unico, nombre) : cliente + ClaveSeparador + nombre))
            {
                omitidos.Add(new ItemImportacionDto(HojaCentros, fila, nombre, "Este Cliente ya tiene un centro con este nombre dentro del propio archivo."));
                continue;
            }

            var resultadoContrato = FechaCeldaAyudante.Leer(hoja.Cell(fila, 7));
            if (resultadoContrato.Estado == EstadoCeldaFecha.Ilegible)
            {
                advertencias.Add(new ItemImportacionDto(
                    HojaCentros, fila, nombre,
                    $"La fecha «{resultadoContrato.ValorBruto}» en \"Contrato vigente hasta\" no se pudo interpretar; el centro se importó sin ese dato."));
            }

            resultado.Add(new CentroImportadoDto(
                nombre, cliente, empresa, codigoCentro, direccion, contacto, resultadoContrato.Fecha,
                idsDeEsteCliente.Any(id => centrosExistentes.Contains(ClaveDeCentro(id, nombre))), fila));
        }

        return resultado;
    }

    private static List<TrabajadorImportadoDto> AnalizarTrabajadores(
        HashSet<string> noSeCrearan,
        XLWorkbook libro,
        HashSet<string> nombresEmpresasDisponibles,
        ILookup<string, Guid> dnisExistentes,
        List<ItemImportacionDto> advertencias,
        List<ItemImportacionDto> omitidos)
    {
        var resultado = new List<TrabajadorImportadoDto>();

        if (!libro.Worksheets.TryGetWorksheet(HojaTrabajadores, out var hoja))
        {
            omitidos.Add(new ItemImportacionDto(HojaTrabajadores, 0, "Hoja completa", "No se encontró la hoja \"Trabajadores\" en el archivo."));
            return resultado;
        }

        if (!RotulosEnSuSitio(hoja, HojaTrabajadores, RotulosTrabajadores, obligatorias: 4, omitidos)) return resultado;

        var dnisVistos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var fila in ConContenido(hoja, PrimeraFilaDatos, ColumnasTrabajadores))
        {
            var nombre = TextoCelda(hoja.Cell(fila, 1));
            var apellidos = TextoCelda(hoja.Cell(fila, 2));
            if ((nombre ?? apellidos)?.StartsWith(MarcadorEjemplo, StringComparison.OrdinalIgnoreCase) == true) continue;

            var dni = TextoCelda(hoja.Cell(fila, 3))?.Trim().ToUpperInvariant();
            var empresa = TextoCelda(hoja.Cell(fila, 4));

            if (string.IsNullOrWhiteSpace(nombre) || string.IsNullOrWhiteSpace(apellidos) || string.IsNullOrWhiteSpace(dni) || string.IsNullOrWhiteSpace(empresa))
            {
                omitidos.Add(new ItemImportacionDto(
                    HojaTrabajadores, fila, Texto(hoja, fila, [1, 2]), "Faltan datos obligatorios (nombre, apellidos, DNI o empresa)."));
                continue;
            }

            var email = TextoCelda(hoja.Cell(fila, 6));
            if (CampoDemasiadoLargo(
                ("Nombre", nombre, Trabajador.LongitudMaximaNombre), ("Apellidos", apellidos, Trabajador.LongitudMaximaApellidos),
                ("Email", email, Trabajador.LongitudMaximaEmail)) is { } largo)
            {
                omitidos.Add(new ItemImportacionDto(HojaTrabajadores, fila, $"{Resumir(nombre)} {Resumir(apellidos)} ({dni})", largo));
                continue;
            }

            // Criterio único del documento del Trabajador: los marcadores («PENDIENTE», «SIN DNI»...) se omiten con su motivo.
            var documento = CriterioDocumentoIdentidadTrabajador.Clasificar(dni);
            if (!documento.EsValido)
            {
                omitidos.Add(new ItemImportacionDto(HojaTrabajadores, fila, $"{nombre} {apellidos} ({dni})", documento.Error!));
                continue;
            }

            dni = documento.Normalizado!;

            if (!dnisVistos.Add(dni))
            {
                omitidos.Add(new ItemImportacionDto(HojaTrabajadores, fila, $"{nombre} {apellidos} ({dni})", "DNI duplicado dentro del propio archivo."));
                continue;
            }

            if (!nombresEmpresasDisponibles.Contains(empresa))
            {
                omitidos.Add(new ItemImportacionDto(
                    HojaTrabajadores, fila, $"{nombre} {apellidos} ({dni})",
                    MotivoSinEmpresa(empresa, noSeCrearan)));
                continue;
            }

            var resultadoNacimiento = FechaCeldaAyudante.Leer(hoja.Cell(fila, 5));
            if (resultadoNacimiento.Estado == EstadoCeldaFecha.Ilegible)
            {
                advertencias.Add(new ItemImportacionDto(
                    HojaTrabajadores, fila, $"{nombre} {apellidos} ({dni})",
                    $"La fecha de nacimiento «{resultadoNacimiento.ValorBruto}» no se pudo interpretar; el trabajador se importó sin ese dato."));
            }

            if (documento.SeGuardaComoPasaporte)
                advertencias.Add(new ItemImportacionDto(HojaTrabajadores, fila, $"{nombre} {apellidos} ({dni})",
                    CriterioDocumentoIdentidadTrabajador.AvisoPasaporte + "."));

            resultado.Add(new TrabajadorImportadoDto(
                empresa, nombre, apellidos, dni, resultadoNacimiento.Fecha, email, dnisExistentes.Contains(dni), HojaTrabajadores, fila));
        }

        return resultado;
    }

    /// <summary>
    /// Anota como descartados los Clientes que cita otra fila de la misma Empresa y que la suya no asocia. Devuelve los que
    /// esa fila cita de más, estuvieran ya anotados o no.
    /// </summary>
    private static List<string> AnotarDescartados((List<string> Asociados, List<string> Descartados) empresa, IEnumerable<string> citados)
    {
        var deMas = citados.Except(empresa.Asociados, StringComparer.OrdinalIgnoreCase).ToList();
        empresa.Descartados.AddRange(deMas.Except(empresa.Descartados, StringComparer.OrdinalIgnoreCase));
        return deMas;
    }

    /// <summary>
    /// El motivo de la fila cuyo campo no cabe en su columna, con las longitudes del dominio, o <c>null</c> si caben todos.
    /// Va antes de los conjuntos de repetidos: una fila omitida no ocupa la clave de la que venga después.
    /// </summary>
    private static string? CampoDemasiadoLargo(params (string Campo, string? Valor, int Maximo)[] campos)
    {
        foreach (var (campo, valor, maximo) in campos)
            if (valor?.Length > maximo) return $"«{campo}» supera los {maximo} caracteres permitidos.";
        return null;
    }
}
