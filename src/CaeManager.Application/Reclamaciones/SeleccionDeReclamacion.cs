using CaeManager.Domain.Centros;
using CaeManager.Domain.Trabajadores;

namespace CaeManager.Application.Reclamaciones;

/// <summary>El listado en el que se marcaron las filas que se reclaman.</summary>
public enum OrigenSeleccionReclamacion
{
    Trabajadores = 1,
    Empresas = 2,
    Centros = 3,
    ClientesEmpresariales = 4,
}

/// <summary>
/// Las filas marcadas en un listado, como filtro del lote de reclamación. Solo resta: quien la usa aplica además el alcance de
/// quien mira, así que un identificador que no alcanza no aporta nada, igual que uno sin documentos por reclamar. Una lista
/// vacía no deja pasar nada.
///
/// <para>
/// De Trabajadores, los documentos de los marcados. De Empresas, los de los Trabajadores que emplean (los propios de la Empresa
/// los trae <c>ObtenerLoteReclamacionEmpresaQuery</c>). De Centros y de Clientes empresariales, los de los Trabajadores con
/// Asignación activa allí, y lo que falta, solo por lo que exigen esos Centros.
/// </para>
/// </summary>
public sealed record SeleccionDeReclamacion(OrigenSeleccionReclamacion Origen, IReadOnlyList<Guid> Ids)
{
    internal IQueryable<Trabajador> Acotar(IQueryable<Trabajador> trabajadores)
    {
        var ids = Ids;
        return Origen switch
        {
            OrigenSeleccionReclamacion.Trabajadores => trabajadores.Where(t => ids.Contains(t.Id)),
            OrigenSeleccionReclamacion.Empresas => trabajadores.Where(t => t.EmpresaId != null && ids.Contains(t.EmpresaId.Value)),
            OrigenSeleccionReclamacion.Centros or OrigenSeleccionReclamacion.ClientesEmpresariales => trabajadores,
            _ => throw new ArgumentOutOfRangeException(nameof(Origen), Origen, null),
        };
    }

    internal IQueryable<Centro> Acotar(IQueryable<Centro> centros)
    {
        var ids = Ids;
        return Origen switch
        {
            OrigenSeleccionReclamacion.Centros => centros.Where(c => ids.Contains(c.Id)),
            OrigenSeleccionReclamacion.ClientesEmpresariales => centros.Where(c => ids.Contains(c.ClienteId)),
            OrigenSeleccionReclamacion.Trabajadores or OrigenSeleccionReclamacion.Empresas => centros,
            _ => throw new ArgumentOutOfRangeException(nameof(Origen), Origen, null),
        };
    }
}