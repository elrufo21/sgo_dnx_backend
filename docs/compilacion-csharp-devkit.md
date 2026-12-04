# Compilación con C# Dev Kit

El backend utiliza el SDK 7.0.410 indicado en `global.json`. Algunas versiones de C# Dev Kit agregan a la terminal una tarea de datos de proyecto que requiere una versión de .NET incompatible con ese SDK. `Directory.Build.props` desactiva esa tarea durante la compilación normal cuando la extensión la ha inyectado; no cambia el SDK ni el framework del backend.

Desde la carpeta del backend se puede ejecutar normalmente:

```powershell
dotnet run --project src/api
```

La generación de datos iniciada expresamente por el editor sigue siendo independiente de la compilación normal y depende de la compatibilidad de la extensión instalada.
