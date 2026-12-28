using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Plantillas.Commands.IniciarLoteGeneracionDocumentos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plantillas;
using Fuente = CaeManager.Application.Inbound.FormulariosCentro.FuenteFormularioCentro;

namespace CaeManager.Application.Inbound.FormulariosCentro;

/// <summary>
/// B-30. Composición local posterior a la lectura autorizada. Nunca acepta una plantilla del solicitante.
/// La tabla es colectiva. Sin tabla se produce una copia independiente por Trabajador, o una para la Empresa.
/// </summary>
internal sealed class PreparadorFormularioCentroTec(ICompositorFormularioCentroPdf compositor)
{
    /// <summary>Cuántas copias se mandan a componer de una vez: abrir un proceso por cada una alargaría un lote de Trabajadores.</summary>
    internal const int CopiasPorPeticion = 25;

    internal async IAsyncEnumerable<CopiaFormularioTec> GenerarAsync(FormularioCentroTec plantilla, byte[] pdf, DatosFormularioTec datos,
        IReadOnlyList<Guid> elegidos, IReadOnlyDictionary<CasillaFormularioTec, string> ediciones,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var dia = DiaDeNegocio.Hoy();
        var original = pdf.ToArray();
        var tabla = plantilla.Tabla;
        const int limite = IniciarLoteGeneracionDocumentosCommandValidator.MaximoTrabajadoresPorLote;
        if (plantilla.Estado != EstadoConfiguracionPlantilla.Confirmada || plantilla.VersionId == Guid.Empty
            || string.IsNullOrWhiteSpace(plantilla.Idioma) || datos.TenantTecId == Guid.Empty || datos.EmpresaId == Guid.Empty
            || datos.ContratoId == Guid.Empty || plantilla.ContratoId != datos.ContratoId || plantilla.TenantTecId != datos.TenantTecId
            || plantilla.EmpresaId != datos.EmpresaId || datos.Inicio > dia || datos.Fin < dia
            || elegidos.Count > limite || elegidos.Contains(Guid.Empty) || elegidos.Distinct().Count() != elegidos.Count
            || original.Length == 0 || !string.Equals(Convert.ToHexString(SHA256.HashData(original)), plantilla.HuellaSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("La versión o el ámbito del formulario no son válidos.");

        var seleccion = elegidos.ToArray();
        var personas = datos.Asignados.Where(t => seleccion.Contains(t.TrabajadorId)).ToLookup(t => t.TrabajadorId);
        foreach (var id in seleccion)
        {
            var filas = personas[id].ToArray();
            if (filas.Length != 1 || filas[0].EmpresaId != datos.EmpresaId || filas[0].ContratoId != datos.ContratoId
                || filas[0].TenantTecId != datos.TenantTecId)
                throw new InvalidOperationException("La selección no corresponde a las asignaciones del contrato.");
        }

        var comunes = plantilla.Campos.ToArray();
        var columnas = tabla?.Columnas.ToArray() ?? [];
        var campos = comunes.Concat(columnas).ToArray();
        if (campos.Length == 0 || campos.Select(c => c.Id).Distinct().Count() != campos.Length
            || campos.Any(c => !Admitido(c)) || (seleccion.Length == 0 || tabla is not null) && comunes.Any(c => Personal(c.Fuente))
            || tabla is not null && (plantilla.Formato != FormatoOrigenPlantilla.PdfVisual || seleccion.Length == 0
                || tabla.Pagina < 1 || tabla.FilasPorPagina is < 1 or > limite || !double.IsFinite(tabla.Paso) || tabla.Paso <= 0
                || !columnas.Any(c => c.Fuente is Fuente.TrabajadorNombre or Fuente.TrabajadorDocumento)
                || columnas.Max(c => c.Y + c.Alto) > columnas.Min(c => c.Y) + tabla.Paso
                || columnas.Any(c => c.Pagina != tabla.Pagina || c.Alto > tabla.Paso)))
            throw new InvalidOperationException("La configuración de campos o de filas del formulario es incoherente.");

        var abiertos = campos.Where(c => c.Abierto).Select(c => c.Id).ToHashSet();
        var editables = new CasillasEditables(plantilla, seleccion);
        if (ediciones.Count > editables.Maximo || ediciones.Any(p => !editables.Admite(p.Key, p.Value)))
            throw new InvalidOperationException("Solo se pueden editar las casillas abiertas de la selección.");
        var cambios = ediciones.ToImmutableDictionary();

        var copias = tabla is null ? Math.Max(1, seleccion.Length) : 1;
        var repeticiones = tabla is null ? 1 : (seleccion.Length + tabla.FilasPorPagina - 1) / tabla.FilasPorPagina;
        var pendientes = new Queue<(List<ElementoRellenoPlantilla> Elementos, List<CasillaFormularioTec> Vacios, Guid? Individual)>();
        var siguiente = 0;
        while (siguiente < copias || pendientes.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            while (siguiente < copias && pendientes.Count < CopiasPorPeticion)
                pendientes.Enqueue(Preparar(siguiente++));

            var compuestas = await compositor.ComponerAsync(original, plantilla.Formato,
                pendientes.Select(p => (IReadOnlyList<ElementoRellenoPlantilla>)p.Elementos).ToArray(), abiertos, tabla?.Pagina, repeticiones, ct);
            if (compuestas.EsFallido || compuestas.Valor.Count < 1 || compuestas.Valor.Count > pendientes.Count)
                throw new InvalidOperationException("No se pudo componer el formulario.");
            foreach (var resultado in compuestas.Valor)
            {
                var (_, vacios, individual) = pendientes.Dequeue();
                yield return new(plantilla.VersionId, plantilla.Idioma, individual.HasValue ? [individual.Value] : seleccion, resultado, vacios);
            }
        }

        (List<ElementoRellenoPlantilla>, List<CasillaFormularioTec>, Guid?) Preparar(int copia)
        {
            var elementos = new List<ElementoRellenoPlantilla>();
            var vacios = new List<CasillaFormularioTec>();
            void Agregar(CampoFormularioCentro campo, Guid? id, int pagina, double y)
            {
                var clave = new CasillaFormularioTec(campo.Id, id);
                var valor = cambios.TryGetValue(clave, out var manual) ? manual
                    : Valor(campo, datos, id.HasValue ? personas[id.Value].Single() : null, dia);
                if (campo.Obligatorio && string.IsNullOrWhiteSpace(valor) && campo.Tipo != TipoElementoPlantilla.Firma)
                    vacios.Add(clave);
                elementos.Add(new(campo.Tipo, campo.NombreAcroForm, pagina, campo.X, y, campo.Ancho, campo.Alto, valor, ElementoId: campo.Id));
            }

            Guid? individual = tabla is null && seleccion.Length > 0 ? seleccion[copia] : null;
            foreach (var campo in comunes)
            {
                var veces = campo.Pagina == tabla?.Pagina ? repeticiones : 1;
                var pagina = campo.Pagina + (campo.Pagina > tabla?.Pagina ? repeticiones - 1 : 0);
                for (var i = 0; i < veces; i++)
                    Agregar(campo, individual, pagina + i, campo.Y);
            }
            if (tabla is not null)
                for (var i = 0; i < seleccion.Length; i++)
                    foreach (var campo in columnas)
                        Agregar(campo, seleccion[i], tabla.Pagina + i / tabla.FilasPorPagina, campo.Y + i % tabla.FilasPorPagina * tabla.Paso);

            return (elementos, vacios, individual);
        }
    }

    private static bool Personal(Fuente fuente) => fuente is Fuente.TrabajadorNombre or Fuente.TrabajadorDocumento or Fuente.TrabajadorPuesto;

    private static bool Admitido(CampoFormularioCentro c) =>
        c.Id != Guid.Empty && Enum.IsDefined(c.Fuente) && c.Pagina > 0 && double.IsFinite(c.X + c.Y + c.Alto + c.Ancho)
        && c.X >= 0 && c.Y >= 0 && c.Alto > 0 && c.Ancho > 0
        && (c.Fuente != Fuente.Manual || c.Abierto) && (c.Fuente != Fuente.Constante || !string.IsNullOrWhiteSpace(c.Constante))
        && (c.Fuente == Fuente.Firma ? c.Tipo == TipoElementoPlantilla.Firma && !c.Abierto
            : c.Tipo is TipoElementoPlantilla.Texto or TipoElementoPlantilla.Fecha or TipoElementoPlantilla.Checkbox or TipoElementoPlantilla.Constante);

    private static string? Valor(CampoFormularioCentro c, DatosFormularioTec datos, AsignadoFormularioTec? persona, DateOnly dia) =>
        c.Fuente switch
        {
            Fuente.EmpresaRazonSocial => datos.RazonSocial,
            Fuente.EmpresaCif => datos.Cif,
            Fuente.RepresentanteLegal => datos.RepresentanteLegal,
            Fuente.DocumentoRepresentanteLegal => datos.DocumentoRepresentanteLegal,
            Fuente.ResponsablePrl => datos.ResponsablePrl,
            Fuente.DocumentoResponsablePrl => datos.DocumentoResponsablePrl,
            Fuente.TrabajadorNombre => persona?.Nombre,
            Fuente.TrabajadorDocumento => persona?.Documento,
            Fuente.TrabajadorPuesto => persona?.Puesto,
            Fuente.ClienteEmpresarial => datos.ClienteEmpresarial,
            Fuente.CentroNombre => datos.CentroNombre,
            Fuente.CentroDireccion => datos.CentroDireccion,
            Fuente.ContratoReferencia => datos.Referencia,
            Fuente.ContratoInicio => datos.Inicio.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
            Fuente.ContratoFin => datos.Fin?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
            Fuente.FechaGeneracion => dia.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
            Fuente.Constante => c.Constante,
            Fuente.Manual or Fuente.Firma => null,
            _ => throw new InvalidOperationException("Fuente no admitida."),
        };
}

internal sealed class CasillasEditables
{
    private readonly HashSet<Guid> _compartidas = [];
    private readonly HashSet<Guid> _personales = [];
    private readonly HashSet<Guid> _personas;

    internal CasillasEditables(FormularioCentroTec plantilla, IReadOnlyList<Guid> seleccion)
    {
        _personas = seleccion.ToHashSet();
        var destino = plantilla.Tabla is null && seleccion.Count > 0 ? _personales : _compartidas;
        destino.UnionWith(plantilla.Campos.Where(c => c.Abierto).Select(c => c.Id));
        if (plantilla.Tabla is { } tabla)
            _personales.UnionWith(tabla.Columnas.Where(c => c.Abierto).Select(c => c.Id));
    }

    internal long Maximo => _compartidas.Count + (long)_personas.Count * _personales.Count;

    internal bool Admite(CasillaFormularioTec clave, string valor) =>
        valor is { Length: <= PlantillaElemento.LongitudMaximaValorConstante } && !valor.Any(char.IsControl)
        && (clave.TrabajadorId is { } id
            ? _personas.Contains(id) && _personales.Contains(clave.CampoId)
            : _compartidas.Contains(clave.CampoId));
}
