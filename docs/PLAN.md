# Plan de implementación de DBAdmin

## Objetivo

Construir un administrador de bases de datos de escritorio para Windows con WPF. La primera versión permitirá conectarse a MySQL, MariaDB y PostgreSQL, explorar las bases y tablas visibles para el usuario, consultar sus datos y exportar resultados.

Las capturas sirven de referencia para el formulario de conexión, el árbol de objetos, el editor y la cuadrícula. DBAdmin tendrá una interfaz propia en español, con tema oscuro y paneles ajustables.

## Punto de partida

- Solución existente en `E:\dev\wpf\DBAdmin\DBAdmin.slnx`.
- Proyecto WPF `DBAdmin\DBAdmin.csproj` con destino `net10.0-windows`.
- SDK instalado `11.0.100`. Se conservará el destino .NET 10 y la publicación para Windows x64.
- Acceso a MySQL y MariaDB mediante [MySqlConnector](https://www.nuget.org/packages/MySqlConnector) y a PostgreSQL mediante [Npgsql](https://www.nuget.org/packages/Npgsql).

## Fases

| Fase | Trabajo | Criterio de aceptación |
| --- | --- | --- |
| 1. Conexión | Formulario con servidor, puerto, usuario, contraseña, base inicial opcional y modo TLS. Validar campos y permitir cerrar la sesión. Mantener la contraseña en memoria durante la conexión y excluirla de archivos y mensajes de error. | Una conexión válida abre el explorador. Ante credenciales incorrectas o un servidor inaccesible, se informa el error y se puede reintentar. |
| 2. Explorador | Mostrar las bases accesibles y cargar las tablas y vistas al expandir una base. Permitir actualizar el árbol. Seleccionar una tabla o vista con un clic para cargar sus datos. Escapar correctamente los identificadores MySQL. | Se puede abrir una tabla con espacios o caracteres especiales en su nombre y ver hasta 100 filas. La aplicación respeta los permisos de la cuenta. |
| 3. Editor SQL | Ejecutar la selección, si la hay, o el contenido completo con F5. Ejecutar de forma asíncrona y ofrecer cancelación. Mostrar la base activa, el tiempo de ejecución y las filas afectadas cuando el servidor las informe. | Se puede ejecutar una consulta, cancelar una operación larga y corregir un error de sintaxis sin reiniciar la conexión ni perder el texto. |
| 4. Resultados y CSV | Crear columnas según el resultado de la consulta. Distinguir los valores NULL de las cadenas vacías y permitir elegir entre los conjuntos devueltos. Limitar la carga de filas en memoria e indicar cuándo se alcanza el límite. Exportar el conjunto visible como CSV UTF-8. | Se ven los resultados con nombres de columnas repetidos y se exportan correctamente valores con comas, comillas y saltos de línea. La interfaz indica cuántas filas se muestran. |
| 5. Validación y publicación | Probar con una base de desarrollo de MySQL y, por separado, con MariaDB. Validar conexión, navegación, ejecución, cancelación, reconexión y exportación. Publicar el ejecutable y comprobar su arranque. | El ejecutable x64 se inicia en Windows con .NET Desktop Runtime 10 x64 y completa el flujo de conexión, consulta y exportación. |

## Organización del código

- **WPF.** Vistas XAML para conexión, explorador, editor y resultados. Usar enlace de datos donde simplifique la interacción y mantener los detalles del proveedor fuera de la vista.
- **Acceso a datos.** Servicio responsable de abrir y cerrar la sesión, leer metadatos, ejecutar comandos y transmitir errores. Conservar la misma sesión durante el trabajo para mantener la base activa y el estado SQL del usuario.
- **Resultados.** Modelos para columnas, filas y estado de ejecución. Mantener la exportación CSV independiente de la cuadrícula.

## Explorador y edición

- Una selección carga la vista previa. El menú contextual permite copiar el nombre, activar el nodo y actualizar su contenido.
- La barra permite refrescar, crear, eliminar con confirmación, enfocar el editor SQL y filtrar los nodos. MySQL y MariaDB administran bases de datos desde la barra. PostgreSQL administra esquemas de la base conectada y requiere que estén vacíos para eliminarlos.
- El doble clic en una celda editable abre las acciones de aceptar y cancelar. La edición se aplica a vistas previas de tablas con clave primaria y respeta los permisos del servidor.
- Para una conexión remota, indica el nombre DNS o la IP del servidor y su puerto. Usa el modo TLS apropiado para ese servidor.

## Publicación

Desde la raíz de la solución, ejecuta `make build`. El destino equivale al siguiente comando:

```powershell
dotnet publish .\DBAdmin\DBAdmin.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true
```

Salida esperada: `DBAdmin\bin\Release\net10.0-windows\win-x64\publish\DBAdmin.exe`.

Usa `make open` para abrir la carpeta de publicación en el Explorador de Windows.

## Etapas posteriores

Perfiles guardados con almacenamiento seguro de credenciales, pestañas e historial SQL, detalles de columnas e índices, paginación de datos y soporte para otros motores.


## Ampliación del espacio de trabajo

| Fase | Flujo implementado |
| --- | --- |
| Conexión | El formulario permite guardar perfiles globales agrupados. DPAPI protege la contraseña, la cadena de conexión y la credencial SSH con la cuenta actual de Windows. Los cinco motores disponibles son MySQL, MariaDB, PostgreSQL, SQLite y SQL Server. El túnel SSH con contraseña requiere la huella SHA256 del servidor. Workspace y ambos proxies quedan deshabilitados. |
| Explorador | Los nodos de servidor, catálogo y objetos muestran menús y acciones según el contexto. Los catálogos y los detalles de columnas, índices y claves se cargan según se expanden los nodos. |
| Pestañas | Un clic abre la vista previa y el doble clic o Enter abre la tabla en una pestaña. Las consultas conservan su borrador al cambiar de pestaña. Cada tabla ofrece propiedades, datos, ER, generación de datos, estructura, DDL e historial de sesión. |
| Resultados | La búsqueda, los filtros y el orden se aplican sobre las filas cargadas. Cada página muestra hasta 50 filas. La barra inferior navega a la primera, anterior, siguiente y última página. El total con signo + indica el límite de 10 000 filas por ejecución. |

SQLite aplica las operaciones estructurales que admite directamente. PostgreSQL y SQL Server generan un DDL de estructura a partir del catálogo. El modo de edición por lote actualiza filas con clave primaria y revierte el lote si detecta un conflicto. El historial dura lo que dura la sesión.
