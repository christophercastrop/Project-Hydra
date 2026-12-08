using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.CatalogoBase;

/// <summary>
/// Un puesto de trabajo del catálogo de Plataforma (IN-43, D-5): el puesto que se declara en el perfil del Trabajador
/// y que, por <see cref="ReglaPuestoRequisito"/>, propone requisitos de base. Esos requisitos se suman a los del
/// contrato de acceso; nunca los acotan (D-3).
///
/// <para>
/// No es <c>Trabajador.Puesto</c> (texto libre) ni el oficio por Empresa del lado Outbound: aquel es dato del Tenant
/// propietario del Trabajador y este es un catálogo común a todos los Tenants.
/// </para>
///
/// <para>
/// <b>Catálogo global, sin Tenant</b>, como <see cref="RiesgoCatalogo"/>: el runtime solo lo lee, y queda vacío hasta
/// que el técnico de PRL proponga el contenido (D-5) y lo revise un técnico habilitado (CA-7). Se retira con
/// <see cref="Activo"/>, no se borra.
/// </para>
/// </summary>
public sealed class PuestoCatalogo : Entity
{
    public string Codigo { get; private set; } = string.Empty;

    public string Nombre { get; private set; } = string.Empty;

    public bool Activo { get; private set; } = true;

    private PuestoCatalogo()
    {
    }

    private PuestoCatalogo(string codigo, string nombre)
    {
        Codigo = ReglasCatalogoBase.ValidarCodigo(codigo, nameof(codigo));
        Nombre = ReglasCatalogoBase.ValidarTexto(nombre, ReglasCatalogoBase.LongitudMaximaNombre, nameof(nombre));
    }

    public static PuestoCatalogo Nuevo(string codigo, string nombre) => new(codigo, nombre);

    public void Retirar() => Activo = false;

    public void Reactivar() => Activo = true;
}
