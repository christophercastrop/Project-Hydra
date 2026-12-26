using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Importacion;
using ClosedXML.Excel;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using static CaeManager.Infrastructure.Importacion.FilasDeHoja;

namespace CaeManager.Infrastructure.Importacion;

/// <summary>
/// Plantilla simplificada de una sola hoja para dar de alta clientes en masa
/// (ver Project-Hydra-Negocio/tecnico/ROADMAP.md) — a diferencia del formato completo multi-hoja de
/// importación CAE (ClosedXmlImportacionParser). Mismo principio que allí:
/// cada fila es a la vez un Cliente y un Centro con el mismo nombre
/// (ver Centro.cs).
///
/// Cliente ahora exige CIF y Centro exige Empresa (Fase 10) y esta hoja de
/// una sola columna (Cliente/Centro, sin CIF ni Empresa) no recoge ninguno
/// de los dos — así que EjecutarImportacionCommandHandler nunca crea nada
/// desde <see cref="PlanImportacionDto.ClientesCentros"/>: solo reutiliza el
/// Cliente y el Centro que YA existieran. El análisis tiene que prometer
/// exactamente eso: una fila cuyo Cliente o Centro no exista todavía no
/// entra en <c>ClientesCentros</c> — va directa a <see
/// cref="PlanImportacionDto.Omitidos"/> con el mismo motivo que antes solo
/// aparecía al confirmar. "Existe" usa el mismo criterio que la
/// escritura y que <c>ObtenerClientesQuery</c>: Empresa con <c>EsCritico !=
/// null</c> (Cliente empresarial), no cualquier Empresa con ese nombre — una
/// Subcontrata u otra Empresa homónima no cuenta como "el cliente ya existe".
///
/// Invariante «nada se descarta en silencio» (Project-Hydra-Negocio/tecnico/IMPORTACION.md § 3 bis, DCR-12
/// B; auditada en REC-129): la única fila con datos que este analizador salta sin
/// registrar nada es la fila de ejemplo que <see cref="GenerarPlantilla"/>
/// escribe con el marcador <c>EJEMPLO</c> — legítimo y silencioso a
/// propósito, verificado por test. Cualquier otra fila con datos queda en
/// <see cref="PlanImportacionDto.ClientesCentros"/> (Cliente y Centro ya
/// existían, se reutilizan) o en <see cref="PlanImportacionDto.Omitidos"/>
/// con su motivo concreto, también la que no trae nombre. Una fila en blanco se salta y no termina la hoja.
/// </summary>
public class ClosedXmlPlantillaClientesService(ICentrosQueryContext centrosContext, IEmpresasQueryContext empresasContext, IOptions<OpcionesLimitesImportacion>? limites = null) : IPlantillaClientesService
{
    private const string NombreHoja = MotivosDeOmision.HojaClientes;
    private const int FilaCabecera = 1;
    private const int PrimeraFilaDatos = 2;
    private const string MarcadorEjemplo = "EJEMPLO";
    private static readonly int[] Columnas = [1, 2, 3, 4];

    public byte[] GenerarPlantilla()
    {
        using var libro = new XLWorkbook();
        var hoja = libro.Worksheets.Add(NombreHoja);

        hoja.Cell(FilaCabecera, 1).Value = "Cliente / Centro";
        hoja.Cell(FilaCabecera, 2).Value = "Crítico (C/N)";
        hoja.Cell(FilaCabecera, 3).Value = "Dirección";
        hoja.Cell(FilaCabecera, 4).Value = "Contacto";
        hoja.Row(FilaCabecera).Style.Font.Bold = true;

        hoja.Cell(PrimeraFilaDatos, 1).Value = "EJEMPLO — Borra esta fila antes de importar";
        hoja.Cell(PrimeraFilaDatos, 2).Value = "N";
        hoja.Cell(PrimeraFilaDatos, 3).Value = "Calle Ejemplo 1, Ciudad";
        hoja.Cell(PrimeraFilaDatos, 4).Value = "Nombre Apellidos — email@ejemplo.com";

        hoja.Columns().AdjustToContents();

        using var stream = new MemoryStream();
        libro.SaveAs(stream);
        return stream.ToArray();
    }

    public async Task<PlanImportacionDto> AnalizarAsync(Stream archivo, CancellationToken cancellationToken = default)
    {
        // S-C-4: un .xlsx es un .zip; se inspecciona antes de que ClosedXML lo cargue entero.
        InspectorXlsxSeguro.Verificar(archivo, limites?.Value);

        // F3b — Empresas, no la tabla legacy Clientes. Cliente empresarial
        // específicamente (EsCritico != null, igual que
        // EjecutarImportacionCommandHandler y ObtenerClientesQuery) — no
        // cualquier Empresa con ese nombre, que podría ser una Subcontrata u
        // otra contraparte homónima.
        var nombresClientesExistentes = new HashSet<string>(
            await empresasContext.Empresas.Where(e => e.EsCritico != null).Select(c => c.RazonSocial).ToListAsync(cancellationToken),
            StringComparer.OrdinalIgnoreCase);
        var nombresCentrosExistentes = new HashSet<string>(
            await centrosContext.Centros.Select(c => c.Nombre).ToListAsync(cancellationToken), StringComparer.OrdinalIgnoreCase);

        using var libro = new XLWorkbook(archivo);

        var clientesCentros = new List<ClienteCentroImportadoDto>();
        var omitidos = new List<ItemImportacionDto>();

        if (!libro.Worksheets.TryGetWorksheet(NombreHoja, out var hoja))
        {
            omitidos.Add(new ItemImportacionDto(NombreHoja, 0, "Hoja completa", "No se encontró la hoja \"Clientes\" en el archivo."));
            return new PlanImportacionDto(Guid.NewGuid(), [], [], [], [], [], [], omitidos);
        }

        var nombresVistos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var fila in ConContenido(hoja, PrimeraFilaDatos, Columnas))
        {
            var nombre = TextoCelda(hoja.Cell(fila, 1));
            if (nombre is null)
            {
                omitidos.Add(new ItemImportacionDto(NombreHoja, fila, Texto(hoja, fila, Columnas), "Falta el nombre."));
                continue;
            }

            if (nombre.StartsWith(MarcadorEjemplo, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!nombresVistos.Add(nombre))
            {
                omitidos.Add(new ItemImportacionDto(NombreHoja, fila, nombre, "Nombre duplicado dentro del propio archivo."));
                continue;
            }

            var esCritico = string.Equals(TextoCelda(hoja.Cell(fila, 2)), "C", StringComparison.OrdinalIgnoreCase);
            var direccion = TextoCelda(hoja.Cell(fila, 3));
            var contacto = TextoCelda(hoja.Cell(fila, 4));

            // Ninguno de los dos existía en la escritura (ver nota de clase, Fase
            // 10): esta plantilla no puede crear el Cliente porque le falta CIF,
            // ni el Centro porque le falta Empresa. El plan no puede prometer una
            // alta que la confirmación se negará a hacer — se omite aquí mismo,
            // con el mismo motivo (y ya con el número de fila real) que antes solo
            // aparecía al confirmar.
            if (!nombresClientesExistentes.Contains(nombre))
            {
                omitidos.Add(new ItemImportacionDto(
                    NombreHoja, fila, nombre,
                    MotivosDeOmision.ClienteNoExiste));
                continue;
            }

            if (!nombresCentrosExistentes.Contains(nombre))
            {
                omitidos.Add(new ItemImportacionDto(
                    NombreHoja, fila, nombre,
                    MotivosDeOmision.CentroNoExiste));
                continue;
            }

            clientesCentros.Add(new ClienteCentroImportadoDto(nombre, esCritico, direccion, contacto, YaExisteCliente: true, YaExisteCentro: true, Hoja: NombreHoja, Fila: fila));
        }

        return new PlanImportacionDto(Guid.NewGuid(), clientesCentros, [], [], [], [], [], omitidos);
    }
}
