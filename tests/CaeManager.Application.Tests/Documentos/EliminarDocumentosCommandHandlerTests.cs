using CaeManager.Application.Documentos.Commands.EliminarDocumento;
using CaeManager.Application.Documentos.Commands.EliminarDocumentos;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Documentos;

public class EliminarDocumentosCommandHandlerTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task El_borrado_identifica_el_documento_en_uso_y_conserva_las_demas_bajas(
        bool lote, bool sustituto)
    {
        var persona = Guid.NewGuid();
        var tipo = Guid.NewGuid();
        var original = Documento.DeTrabajador(persona, tipo, new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca);
        var operativo = original;
        var repositorio = new DocumentoRepositorioFalso();
        repositorio.Agregar(original);
        if (sustituto)
        {
            operativo = Documento.DeTrabajador(persona, tipo, new DateOnly(2026, 2, 1), VigenciaDocumento.NoCaduca);
            original.SustituirPor(operativo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
            repositorio.Agregar(operativo);
        }

        var usuario = new CurrentUserServiceFalso(Guid.NewGuid());
        var unidad = new UnitOfWorkFalso { ExcepcionAlGuardar = new DocumentoValidadoException(new InvalidOperationException()) };
        var proyectos = new ProyectosQueryContextFalso();
        var alcance = new AlcanceDatosServiceFalso();
        if (lote)
        {
            var otro = Documento.DeTrabajador(persona, Guid.NewGuid(), new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca);
            repositorio.Agregar(otro);
            unidad.ExcepcionAlGuardar = null;
            unidad.AlGuardar = () => unidad.ExcepcionAlGuardar = new DocumentoValidadoException(new InvalidOperationException());
            var resultado = await new EliminarDocumentosCommandHandler(repositorio, alcance, proyectos, unidad, usuario)
                .Handle(new([otro.Id, operativo.Id]), default);
            resultado.EsExitoso.Should().BeTrue();
            resultado.Valor.IdsEliminados.Should().Equal(otro.Id);
            resultado.Valor.Errores.Should().ContainSingle().Which.Should().Contain(operativo.Id.ToString()).And.Contain("borrar");
            otro.EstaEliminado.Should().BeTrue();
        }
        else
        {
            var resultado = await new EliminarDocumentoCommandHandler(repositorio, alcance, proyectos, unidad, usuario)
                .Handle(new(operativo.Id), default);
            resultado.Error.Codigo.Should().Be("Documento.EnUso");
            resultado.Error.Mensaje.Should().Contain("borrar");
        }

        unidad.TokensDeGuardado.Should().HaveCount(lote ? 2 : 1);
        operativo.EstaEliminado.Should().BeFalse();
        original.EstaEliminado.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_seleccion_anterior_a_la_sustitucion_no_borra_el_historial(bool lote)
    {
        var persona = Guid.NewGuid();
        var tipo = Guid.NewGuid();
        var anterior = Documento.DeTrabajador(persona, tipo, new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca);
        var nuevo = Documento.DeTrabajador(persona, tipo, new DateOnly(2026, 2, 1), VigenciaDocumento.NoCaduca);
        var repositorio = new DocumentoRepositorioFalso();
        repositorio.Agregar(anterior);
        repositorio.Agregar(nuevo);
        var seleccion = anterior.Id;
        anterior.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        var usuario = new CurrentUserServiceFalso(Guid.NewGuid());
        var unidad = new UnitOfWorkFalso();
        var proyectos = new ProyectosQueryContextFalso();
        var alcance = new AlcanceDatosServiceFalso();
        if (lote)
        {
            var resultado = await new EliminarDocumentosCommandHandler(repositorio, alcance, proyectos, unidad, usuario)
                .Handle(new([seleccion]), default);
            resultado.Valor.Eliminados.Should().Be(0);
            resultado.Valor.Errores.Should().ContainSingle().Which.Should().Contain(seleccion.ToString()).And.Contain("historial");
        }
        else
        {
            var resultado = await new EliminarDocumentoCommandHandler(repositorio, alcance, proyectos, unidad, usuario)
                .Handle(new(seleccion), default);
            resultado.Error.Codigo.Should().Be("Documento.EnHistorial");
        }
        anterior.EstaEliminado.Should().BeFalse();
        anterior.SustituidoPorDocumentoId.Should().Be(nuevo.Id);
    }

    [Fact]
    public async Task Elimina_todos_los_documentos_existentes()
    {
        var uno = Documento.DeTrabajador(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca);
        var dos = Documento.DeTrabajador(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca);
        var repositorio = new DocumentoRepositorioFalso();
        repositorio.Agregar(uno);
        repositorio.Agregar(dos);
        var unitOfWork = new UnitOfWorkFalso();
        var handler = new EliminarDocumentosCommandHandler(
            repositorio, new AlcanceDatosServiceFalso(), new ProyectosQueryContextFalso(), unitOfWork, new CurrentUserServiceFalso(Guid.NewGuid()));

        var resultado = await handler.Handle(new EliminarDocumentosCommand([uno.Id, dos.Id]), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Eliminados.Should().Be(2);
        resultado.Valor.Errores.Should().BeEmpty();
        uno.EstaEliminado.Should().BeTrue();
        dos.EstaEliminado.Should().BeTrue();
    }

    [Fact]
    public async Task Reporta_error_por_cada_id_inexistente_sin_fallar_el_resto()
    {
        var existente = Documento.DeTrabajador(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca);
        var repositorio = new DocumentoRepositorioFalso();
        repositorio.Agregar(existente);
        var unitOfWork = new UnitOfWorkFalso();
        var handler = new EliminarDocumentosCommandHandler(
            repositorio, new AlcanceDatosServiceFalso(), new ProyectosQueryContextFalso(), unitOfWork, new CurrentUserServiceFalso(Guid.NewGuid()));

        var resultado = await handler.Handle(
            new EliminarDocumentosCommand([existente.Id, Guid.NewGuid()]), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Eliminados.Should().Be(1);
        resultado.Valor.Errores.Should().ContainSingle();
        existente.EstaEliminado.Should().BeTrue();
        // FS-09: el lote devuelve los ids que sí eliminó, para que el aviso ofrezca
        // «Deshacer» solo sobre ellos; el id inexistente no se ofrece.
        resultado.Valor.IdsEliminados.Should().Equal([existente.Id]);
    }

    [Fact]
    public async Task No_elimina_un_documento_de_cliente_fuera_de_la_cartera()
    {
        var clienteAjeno = Guid.NewGuid();
        var documento = Documento.DeCliente(clienteAjeno, Guid.NewGuid(), new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca);
        var repositorio = new DocumentoRepositorioFalso();
        repositorio.Agregar(documento);
        var unitOfWork = new UnitOfWorkFalso();
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()]);
        var handler = new EliminarDocumentosCommandHandler(repositorio, alcance, new ProyectosQueryContextFalso(), unitOfWork, new CurrentUserServiceFalso(Guid.NewGuid()));

        var resultado = await handler.Handle(new EliminarDocumentosCommand([documento.Id]), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Eliminados.Should().Be(0);
        resultado.Valor.Errores.Should().ContainSingle();
        documento.EstaEliminado.Should().BeFalse();
    }

    [Fact]
    public async Task No_borra_ninguno_del_lote_sin_identidad_resuelta()
    {
        // Se comprueba antes del bucle a propósito: un éxito parcial sin autor
        // no es un éxito parcial, y dejar la mitad del lote borrada sin poder
        // decir quién lo hizo es peor que no borrar nada.
        var documento = Documento.DeTrabajador(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca);
        var repositorio = new DocumentoRepositorioFalso();
        repositorio.Agregar(documento);
        var handler = new EliminarDocumentosCommandHandler(
            repositorio, new AlcanceDatosServiceFalso(), new ProyectosQueryContextFalso(),
            new UnitOfWorkFalso(), new CurrentUserServiceFalso(usuarioId: null));

        var resultado = await handler.Handle(new EliminarDocumentosCommand([documento.Id]), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Documento.SinIdentidad");
        documento.EstaEliminado.Should().BeFalse();
    }
}
