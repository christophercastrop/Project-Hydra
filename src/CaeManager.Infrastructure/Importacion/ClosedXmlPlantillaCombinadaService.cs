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
public class ClosedXmlPlantillaCombinadaService(ICentrosQueryContext centrosContext, IEmpresasQueryContext empresasContext, ITrabajadoresQueryContext trabajadoresContext, IOptions<OpcionesLimitesImportacion>? limites = null) : IPlantillaCombinadaService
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
    private static readonly int[] ColumnasClientes = [1, 2, 3];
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
        hojaClientes.Cell(FilaCabecera, 1).Value = "Razón social";
        hojaClientes.Cell(FilaCabecera, 2).Value = "CIF";
        hojaClientes.Cell(FilaCabecera, 3).Value = "Crítico (C/N)";
        hojaClientes.Row(FilaCabecera).Style.Font.Bold = true;
        hojaClientes.Cell(PrimeraFilaDatos, 1).Value = "EJEMPLO — Borra esta fila antes de importar";
        hojaClientes.Cell(PrimeraFilaDatos, 2).Value = "B12345674";
        hojaClientes.Cell(PrimeraFilaDatos, 3).Value = "N";
        hojaClientes.Columns().AdjustToContents();

        var hojaEmpresas = libro.Worksheets.Add(HojaEmpresas);
        hojaEmpresas.Cell(FilaCabecera, 1).Value = "Razón social";
        hojaEmpresas.Cell(FilaCabecera, 2).Value = "Clientes asociados (separados por ;)";
        hojaEmpresas.Row(FilaCabecera).Style.Font.Bold = true;
        hojaEmpresas.Cell(PrimeraFilaDatos, 1).Value = "EJEMPLO — Borra esta fila antes de importar";
        hojaEmpresas.Cell(PrimeraFilaDatos, 2).Value = "Cliente Ejemplo S.A.;Otro Cliente S.L.";
        hojaEmpresas.Columns().AdjustToContents();

        var hojaCentros = libro.Worksheets.Add(HojaCentros);
        hojaCentros.Cell(FilaCabecera, 1).Value = "Nombre";
        hojaCentros.Cell(FilaCabecera, 2).Value = "Cliente";
        hojaCentros.Cell(FilaCabecera, 3).Value = "Empresa";
        hojaCentros.Cell(FilaCabecera, 4).Value = "Código";
        hojaCentros.Cell(FilaCabecera, 5).Value = "Dirección";
        hojaCentros.Cell(FilaCabecera, 6).Value = "Contacto";
        hojaCentros.Cell(FilaCabecera, 7).Value = "Contrato vigente hasta";
        hojaCentros.Row(FilaCabecera).Style.Font.Bold = true;
        hojaCentros.Cell(PrimeraFilaDatos, 1).Value = "EJEMPLO — Borra esta fila antes de importar";
        hojaCentros.Cell(PrimeraFilaDatos, 2).Value = "Cliente Ejemplo S.A.";
        hojaCentros.Cell(PrimeraFilaDatos, 3).Value = "Empresa Ejemplo S.L.";
        hojaCentros.Columns().AdjustToContents();

        var hojaTrabajadores = libro.Worksheets.Add(HojaTrabajadores);
        hojaTrabajadores.Cell(FilaCabecera, 1).Value = "Nombre";
        hojaTrabajadores.Cell(FilaCabecera, 2).Value = "Apellidos";
        hojaTrabajadores.Cell(FilaCabecera, 3).Value = "DNI";
        hojaTrabajadores.Cell(FilaCabecera, 4).Value = "Empresa";
        hojaTrabajadores.Cell(FilaCabecera, 5).Value = "Fecha de nacimiento";
        hojaTrabajadores.Cell(FilaCabecera, 6).Value = "Email";
        hojaTrabajadores.Row(FilaCabecera).Style.Font.Bold = true;
        hojaTrabajadores.Cell(PrimeraFilaDatos, 1).Value = "EJEMPLO — Borra esta fila antes de importar";
        hojaTrabajadores.Cell(PrimeraFilaDatos, 3).Value = "12345678Z";
        hojaTrabajadores.Cell(PrimeraFilaDatos, 4).Value = "Empresa Ejemplo S.L.";
        hojaTrabajadores.Columns().AdjustToContents();

        using var stream = new MemoryStream();
        libro.SaveAs(stream);
        return stream.ToArray();
    }

    public async Task<PlanImportacionCombinadaDto> AnalizarAsync(
        Stream archivo, ExistentesEnAmbito? ambito, CancellationToken cancellationToken = default)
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
        var nombresClientesDisponibles = new HashSet<string>(
            clientesExistentes.Where(c => c.EsCritico != null && (ambito is null || ambito.Cliente(c.RazonSocial))).Select(c => c.RazonSocial), StringComparer.OrdinalIgnoreCase);

        var nombresEmpresasExistentes = new HashSet<string>(
            (await empresasContext.Empresas.Select(e => e.RazonSocial).ToListAsync(cancellationToken))
                .Where(r => ambito is null || ambito.Empresa(r)), StringComparer.OrdinalIgnoreCase);
        var nombresEmpresasDisponibles = new HashSet<string>(nombresEmpresasExistentes, StringComparer.OrdinalIgnoreCase);

        var centrosExistentes = new HashSet<string>(
            (await centrosContext.Centros.ConSuClienteEmpresarial(empresasContext.Empresas).ToListAsync(cancellationToken))
            .Where(c => ambito is null || ambito.Centro(c.RazonSocialClienteEmpresarial, c.NombreCentro))
            .Select(c => c.RazonSocialClienteEmpresarial + ClaveSeparador + c.NombreCentro),
            StringComparer.OrdinalIgnoreCase);

        var dnisExistentes = new HashSet<string>(
            (await trabajadoresContext.Trabajadores.Where(t => t.Dni != null).Select(t => t.Dni!).ToListAsync(cancellationToken))
                .Where(d => ambito is null || ambito.Dni(d)),
            StringComparer.OrdinalIgnoreCase);

        using var libro = new XLWorkbook(archivo);

        var advertencias = new List<ItemImportacionDto>();
        var omitidos = new List<ItemImportacionDto>();

        var clientesOmitidos = new List<ClienteOmitidoDto>();
        var clientes = AnalizarClientes(libro, cifsExistentes, omitidos, clientesOmitidos);
        foreach (var c in clientes) nombresClientesDisponibles.Add(c.RazonSocial);

        var empresas = AnalizarEmpresas(libro, nombresEmpresasExistentes, nombresClientesDisponibles, advertencias, omitidos);
        foreach (var e in empresas) nombresEmpresasDisponibles.Add(e.RazonSocial);

        var centros = AnalizarCentros(libro, nombresClientesDisponibles, nombresEmpresasDisponibles, centrosExistentes, advertencias, omitidos);
        var trabajadores = AnalizarTrabajadores(libro, nombresEmpresasDisponibles, dnisExistentes, advertencias, omitidos);

        // Cada análisis es su propia operación: el Id viaja en el plan hasta confirmar (ver PlanImportacionCombinadaDto).
        return new PlanImportacionCombinadaDto(Guid.NewGuid(), clientes, empresas, centros, trabajadores, advertencias, omitidos, clientesOmitidos);
    }

    private static List<ClienteImportadoDto> AnalizarClientes(
        XLWorkbook libro, HashSet<string> cifsExistentes, List<ItemImportacionDto> omitidos, List<ClienteOmitidoDto> clientesOmitidos)
    {
        var resultado = new List<ClienteImportadoDto>();

        if (!libro.Worksheets.TryGetWorksheet(HojaClientes, out var hoja))
        {
            omitidos.Add(new ItemImportacionDto(HojaClientes, 0, "Hoja completa", "No se encontró la hoja \"Clientes\" en el archivo."));
            return resultado;
        }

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

            if (!cifsVistos.Add(cif))
            {
                omitidos.Add(new ItemImportacionDto(HojaClientes, fila, razonSocial, "Identificación fiscal duplicada dentro del propio archivo."));
                clientesOmitidos.Add(new ClienteOmitidoDto(razonSocial, cif));
                continue;
            }

            resultado.Add(new ClienteImportadoDto(razonSocial, cif, critico == "C", cifsExistentes.Contains(cif), fila));
        }

        return resultado;
    }

    private static List<EmpresaCombinadaImportadaDto> AnalizarEmpresas(
        XLWorkbook libro,
        HashSet<string> nombresEmpresasExistentes,
        HashSet<string> nombresClientesDisponibles,
        List<ItemImportacionDto> advertencias,
        List<ItemImportacionDto> omitidos)
    {
        var resultado = new List<EmpresaCombinadaImportadaDto>();

        if (!libro.Worksheets.TryGetWorksheet(HojaEmpresas, out var hoja))
        {
            omitidos.Add(new ItemImportacionDto(HojaEmpresas, 0, "Hoja completa", "No se encontró la hoja \"Empresas\" en el archivo."));
            return resultado;
        }

        // Por cada Empresa ya leída, los Clientes de su fila y los que el archivo cita sin que se asocien (ClientesDescartados).
        var vistas = new Dictionary<string, (List<string> Asociados, List<string> Descartados)>(StringComparer.OrdinalIgnoreCase);

        // La última Empresa nombrada en la hoja, si se leyó: la de una fila de continuación, que solo trae Clientes.
        string? empresaAnterior = null;

        foreach (var fila in ConContenido(hoja, PrimeraFilaDatos, ColumnasEmpresas))
        {
            var citados = (TextoCelda(hoja.Cell(fila, 2)) ?? "")
                .Split(SeparadorLista, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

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
            var clientesAsociados = new List<string>();
            var clientesDescartados = new List<string>();

            foreach (var nombreCliente in citados)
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

            vistas[razonSocial] = (clientesAsociados, clientesDescartados);
            resultado.Add(new EmpresaCombinadaImportadaDto(razonSocial, clientesAsociados, yaExiste, fila, clientesDescartados));
        }

        return resultado;
    }

    private static List<CentroImportadoDto> AnalizarCentros(
        XLWorkbook libro,
        HashSet<string> nombresClientesDisponibles,
        HashSet<string> nombresEmpresasDisponibles,
        HashSet<string> centrosExistentes,
        List<ItemImportacionDto> advertencias,
        List<ItemImportacionDto> omitidos)
    {
        var resultado = new List<CentroImportadoDto>();

        if (!libro.Worksheets.TryGetWorksheet(HojaCentros, out var hoja))
        {
            omitidos.Add(new ItemImportacionDto(HojaCentros, 0, "Hoja completa", "No se encontró la hoja \"Centros\" en el archivo."));
            return resultado;
        }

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
                    HojaCentros, fila, nombre, $"No se encontró la empresa \"{empresa}\" (ni en el sistema ni en la hoja Empresas de este archivo)."));
                continue;
            }

            var clave = cliente + ClaveSeparador + nombre;
            if (!clavesVistas.Add(clave))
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
                nombre, cliente, empresa, codigoCentro, direccion, contacto, resultadoContrato.Fecha, centrosExistentes.Contains(clave), fila));
        }

        return resultado;
    }

    private static List<TrabajadorImportadoDto> AnalizarTrabajadores(
        XLWorkbook libro,
        HashSet<string> nombresEmpresasDisponibles,
        HashSet<string> dnisExistentes,
        List<ItemImportacionDto> advertencias,
        List<ItemImportacionDto> omitidos)
    {
        var resultado = new List<TrabajadorImportadoDto>();

        if (!libro.Worksheets.TryGetWorksheet(HojaTrabajadores, out var hoja))
        {
            omitidos.Add(new ItemImportacionDto(HojaTrabajadores, 0, "Hoja completa", "No se encontró la hoja \"Trabajadores\" en el archivo."));
            return resultado;
        }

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
                    $"No se encontró la empresa \"{empresa}\" (ni en el sistema ni en la hoja Empresas de este archivo)."));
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
