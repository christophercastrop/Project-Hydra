using CaeManager.Application.Centros.Queries.ObtenerDocumentacionBloqueantePendiente;
using CaeManager.Application.Reclamaciones.Queries.ObtenerReclamacionAEmpresaEmpleadora;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Reclamaciones;

/// <summary>
/// Lo pendiente de subir de una Empresa que ningún Trabajador activo sostiene (fila sin Trabajador) es de la Empresa:
/// sale al pedirlo entero y no al acotar a personas concretas ni a otra Empresa.
/// </summary>
public class PendientesDeSubirSinTrabajadorTests
{
    private readonly Guid _empresa = Guid.NewGuid();
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private readonly Trabajador _delaEmpresa;

    public PendientesDeSubirSinTrabajadorTests()
    {
        _delaEmpresa = Trabajador.DeEmpresa(_empresa, "Ana", "Demo", "12345678Z");
        _trabajadores.ListaTrabajadores.Add(_delaEmpresa);
    }

    [Fact]
    public async Task Sale_al_pedir_lo_de_la_Empresa_entera() =>
        (await ConsultarAsync(_empresa, trabajadorIds: null)).Should().ContainSingle().Which.TrabajadorId.Should().BeNull();

    [Fact]
    public async Task No_sale_al_acotar_a_Trabajadores_concretos() =>
        (await ConsultarAsync(_empresa, trabajadorIds: [_delaEmpresa.Id])).Should().BeEmpty();

    [Fact]
    public async Task No_sale_para_otra_Empresa()
    {
        var otra = Guid.NewGuid();
        _trabajadores.ListaTrabajadores.Add(Trabajador.DeEmpresa(otra, "Luis", "Demo", "77189989B"));

        (await ConsultarAsync(otra, trabajadorIds: null)).Should().BeEmpty();
    }

    private Task<IReadOnlyList<DocumentacionBloqueantePendienteDto>> ConsultarAsync(Guid empresaPedida, IReadOnlyList<Guid>? trabajadorIds)
    {
        IReadOnlyList<DocumentacionBloqueantePendienteDto> filas =
        [
            new(Guid.NewGuid(), "Nave Norte", null, null, Guid.NewGuid(), "Seguro", EmpresaId: _empresa,
                Ambito: AmbitoAplicacion.Empresa, Situacion: SituacionDeRequisitoBloqueante.PendienteDeSubirAPlataforma),
        ];
        return new ObtenerPendientesDeSubirAPlataformaEmpresaQueryHandler(
                new MediatorFalso { Respuesta = filas }, new AlcanceDatosServiceFalso(), _trabajadores)
            .Handle(new ObtenerPendientesDeSubirAPlataformaEmpresaQuery(empresaPedida, TrabajadorIds: trabajadorIds), CancellationToken.None);
    }
}
