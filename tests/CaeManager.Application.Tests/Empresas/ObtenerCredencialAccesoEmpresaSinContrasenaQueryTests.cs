using CaeManager.Application.Tests.Auditoria;
using CaeManager.Application.Empresas;
using CaeManager.Application.Empresas.Queries.ObtenerCredencialAccesoEmpresa;
using CaeManager.Application.Empresas.Queries.ObtenerCredencialAccesoEmpresaSinContrasena;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Domain.Empresas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Empresas;

/// <summary>
/// DEC-53/DEC-62: esta consulta precarga el formulario de edición sin la
/// contraseña — su DTO no tiene esa propiedad, así que la proyección de EF
/// nunca la lee ni el protector la descifra.
/// </summary>
public class ObtenerCredencialAccesoEmpresaSinContrasenaQueryTests
{
    [Fact]
    public async Task Devuelve_los_campos_no_sensibles_de_la_credencial()
    {
        var empresaId = Guid.NewGuid();
        var contexto = new EmpresasQueryContextFalso();
        contexto.ListaCredencialesAccesoEmpresa.Add(new CredencialAccesoEmpresa(
            empresaId, "https://portal.example", "campo", "usuario", "secreta", "notas"));

        var handler = new ObtenerCredencialAccesoEmpresaSinContrasenaQueryHandler(
            contexto, new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsVisibles: [empresaId]), new RegistroAccesoDatoSensibleFalso());

        var resultado = await handler.Handle(new ObtenerCredencialAccesoEmpresaSinContrasenaQuery(empresaId), CancellationToken.None);

        resultado.Should().NotBeNull();
        resultado!.UrlAcceso.Should().Be("https://portal.example");
        resultado.CampoEmpresa.Should().Be("campo");
        resultado.Usuario.Should().Be("usuario");
        resultado.Notas.Should().Be("notas");
    }

    [Fact]
    public async Task Fuera_de_cartera_de_gestion_no_se_lee_ni_siquiera_la_tabla()
    {
        var handler = new ObtenerCredencialAccesoEmpresaSinContrasenaQueryHandler(
            new EmpresasQueryContextQueExplota(),
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsVisibles: []), new RegistroAccesoDatoSensibleFalso());

        var resultado = await handler.Handle(
            new ObtenerCredencialAccesoEmpresaSinContrasenaQuery(Guid.NewGuid()), CancellationToken.None);

        resultado.Should().BeNull();
    }

    /// <summary>Un usuario de portal está en la cartera de LECTURA de su contratista pero no en la de GESTIÓN.</summary>
    [Fact]
    public async Task Usuario_de_portal_no_precarga_el_formulario_de_edicion_de_su_contratista()
    {
        var empresaId = Guid.NewGuid();
        var handler = new ObtenerCredencialAccesoEmpresaSinContrasenaQueryHandler(
            new EmpresasQueryContextQueExplota(),
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsVisibles: [empresaId], empresaIdsParaGestion: []), new RegistroAccesoDatoSensibleFalso());

        var resultado = await handler.Handle(new ObtenerCredencialAccesoEmpresaSinContrasenaQuery(empresaId), CancellationToken.None);

        resultado.Should().BeNull();
    }

    [Fact]
    public async Task La_precarga_no_devuelve_una_direccion_con_credenciales_incrustadas()
    {
        var empresaId = Guid.NewGuid();
        var contexto = new EmpresasQueryContextFalso();
        contexto.ListaCredencialesAccesoEmpresa.Add(new CredencialAccesoEmpresa(
            empresaId, "https://usuario-ficticio:clave-ficticia@portal.example", "campo", "usuario", "secreta", "notas"));
        var handler = new ObtenerCredencialAccesoEmpresaSinContrasenaQueryHandler(
            contexto, new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsVisibles: [empresaId]), new RegistroAccesoDatoSensibleFalso());

        var resultado = await handler.Handle(new ObtenerCredencialAccesoEmpresaSinContrasenaQuery(empresaId), CancellationToken.None);

        resultado!.UrlAcceso.Should().BeNull();
        resultado.UrlAccesoOculta.Should().BeTrue();
    }

    /// <summary>La lectura con doble factor y registro es donde se puede ver: ocultarla también ahí dejaría la dirección perdida.</summary>
    [Fact]
    public async Task La_lectura_completa_devuelve_la_direccion_guardada_y_deja_registrado_el_acceso()
    {
        var empresaId = Guid.NewGuid();
        var contexto = new EmpresasQueryContextFalso();
        contexto.ListaCredencialesAccesoEmpresa.Add(new CredencialAccesoEmpresa(
            empresaId, "https://usuario-ficticio:clave-ficticia@portal.example", "campo", "usuario", "secreta", "notas"));
        var registro = new RegistroAccesoDatoSensibleFalso();
        var handler = new ObtenerCredencialAccesoEmpresaQueryHandler(
            contexto, new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsVisibles: [empresaId]), registro);

        var resultado = await handler.Handle(new ObtenerCredencialAccesoEmpresaQuery(empresaId), CancellationToken.None);

        resultado!.UrlAcceso.Should().Be("https://usuario-ficticio:clave-ficticia@portal.example");
        registro.Registrados.Should().ContainSingle();
    }

    private sealed class EmpresasQueryContextQueExplota : IEmpresasQueryContext
    {
        private static IQueryable<T> Explota<T>() =>
            throw new InvalidOperationException(
                "La consulta llegó a la base de datos con el agregado fuera de la cartera del usuario.");

        public IQueryable<Empresa> Empresas => Explota<Empresa>();
        public IQueryable<CredencialAccesoEmpresa> CredencialesAccesoEmpresa => Explota<CredencialAccesoEmpresa>();
        public IQueryable<PlataformaCaeClienteEmpresarial> PlataformasCaeClienteEmpresarial => Explota<PlataformaCaeClienteEmpresarial>();
        public IQueryable<AccesoPlataformaCaeEmpresa> AccesosPlataformaCaeEmpresa => Explota<AccesoPlataformaCaeEmpresa>();
        public IQueryable<DelegacionEmpresa> DelegacionesEmpresa => Explota<DelegacionEmpresa>();
        public IQueryable<OficioEmpresa> OficiosEmpresa => Explota<OficioEmpresa>();
        public IQueryable<CaeManager.Domain.RelacionesEmpresariales.RelacionEmpresarial> RelacionesEmpresariales =>
            Explota<CaeManager.Domain.RelacionesEmpresariales.RelacionEmpresarial>();
    }
}
