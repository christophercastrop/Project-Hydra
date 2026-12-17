using System.Text.Json;
using CaeManager.Domain.Plantillas;
using Fuente = CaeManager.Application.Inbound.FormulariosCentro.FuenteFormularioCentro;

namespace CaeManager.Application.Inbound.FormulariosCentro;

internal static class ProyeccionFormularioCentro
{
    private sealed record Caja(Guid Id, string Tipo, string? Fuente, int Pagina, double X, double Y,
        double Ancho, double Alto, bool Abierto, bool Columna, bool Obligatorio, string? NombreAcroForm, string? Constante);

    internal static FormularioCentroTec? Crear(EdicionFormularioCentroTec edicion, Guid tec, Guid empresa)
    {
        if (!Enum.TryParse<FormatoOrigenPlantilla>(edicion.Formato, out var formato) || formato.ToString() != edicion.Formato
            || formato is not (FormatoOrigenPlantilla.PdfConCampos or FormatoOrigenPlantilla.PdfVisual))
            return null;
        var cajas = JsonSerializer.Deserialize<Caja[]>(edicion.Elementos);
        if (cajas is not { Length: > 0 })
            return null;
        var comunes = new List<CampoFormularioCentro>();
        var columnas = new List<CampoFormularioCentro>();
        foreach (var caja in cajas)
        {
            if (caja is null || !Enum.TryParse<TipoElementoPlantilla>(caja.Tipo, out var tipo) || tipo.ToString() != caja.Tipo)
                return null;
            Fuente? fuente = caja.Fuente switch
            {
                null when tipo == TipoElementoPlantilla.Firma => Fuente.Firma,
                nameof(FuenteDatoPlantilla.EmpresaRazonSocial) => Fuente.EmpresaRazonSocial,
                nameof(FuenteDatoPlantilla.EmpresaCif) => Fuente.EmpresaCif,
                nameof(FuenteDatoPlantilla.EmpresaRepresentanteLegal) => Fuente.RepresentanteLegal,
                nameof(FuenteDatoPlantilla.EmpresaResponsablePrl) => Fuente.ResponsablePrl,
                nameof(FuenteDatoPlantilla.TrabajadorNombreCompleto) => Fuente.TrabajadorNombre,
                nameof(FuenteDatoPlantilla.TrabajadorDni) => Fuente.TrabajadorDocumento,
                nameof(FuenteDatoPlantilla.TrabajadorPuesto) => Fuente.TrabajadorPuesto,
                nameof(FuenteDatoPlantilla.ClienteRazonSocial) => Fuente.ClienteEmpresarial,
                nameof(FuenteDatoPlantilla.CentroNombre) => Fuente.CentroNombre,
                nameof(FuenteDatoPlantilla.CentroDireccion) => Fuente.CentroDireccion,
                nameof(FuenteDatoPlantilla.DocumentoFechaGeneracion) => Fuente.FechaGeneracion,
                nameof(FuenteDatoPlantilla.Manual) => Fuente.Manual,
                nameof(FuenteDatoPlantilla.Constante) => Fuente.Constante,
                _ => null
            };
            if (fuente is null)
                return null;
            (caja.Columna ? columnas : comunes).Add(new(caja.Id, fuente.Value, tipo, caja.Pagina,
                caja.X, caja.Y, caja.Ancho, caja.Alto, caja.Abierto, caja.Obligatorio, caja.NombreAcroForm, caja.Constante));
        }
        TablaFormularioCentro? tabla = null;
        if (columnas.Count > 0)
        {
            if (edicion.FilasPorPagina is not { } filas || edicion.Paso is not { } paso)
                return null;
            tabla = new(columnas[0].Pagina, filas, paso, columnas);
        }
        else if (edicion.FilasPorPagina.HasValue || edicion.Paso.HasValue)
            return null;
        return new(tec, edicion.ContratoAccesoId, empresa, edicion.VersionId, edicion.Idioma,
            EstadoConfiguracionPlantilla.Confirmada, formato, edicion.HuellaSha256, comunes, tabla);
    }
}
