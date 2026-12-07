---
title: MySqlConnectorServiceCollectionExtensions.AddKeyedMySqlDataSource methods
---

# MySqlConnectorServiceCollectionExtensions.AddKeyedMySqlDataSource method (1 of 3)

Registers a [`MySqlDataSource`](../../MySqlDataSourceType/) and a [`MySqlConnection`](../../MySqlConnectionType/) in the IServiceCollection.

```csharp
public static IServiceCollection AddKeyedMySqlDataSource(this IServiceCollection serviceCollection, 
    object? serviceKey, string connectionString, 
    ServiceLifetime connectionLifetime = ServiceLifetime.Transient, 
    ServiceLifetime dataSourceLifetime = ServiceLifetime.Singleton)
```

| parameter | description |
| --- | --- |
| serviceCollection | The IServiceCollection to add services to. |
| serviceKey | The ServiceKey of the service. |
| connectionString | A MySQL connection string. |
| connectionLifetime | The lifetime with which to register the [`MySqlConnection`](../../MySqlConnectionType/) in the container. Defaults to Transient. |
| dataSourceLifetime | The lifetime with which to register the [`MySqlDataSource`](../../MySqlDataSourceType/) service in the container. Defaults to Singleton. |

## Return Value

The same service collection so that multiple calls can be chained.

## Remarks

If the *serviceKey* is a `string`, it will automatically be used to initialize the data source name.

## See Also

* class [MySqlConnectorServiceCollectionExtensions](../../MySqlConnectorServiceCollectionExtensionsType/)
* namespace [MySqlConnector](../../MySqlConnectorServiceCollectionExtensionsType/)
* assembly [MySqlConnector](../../../MySqlConnectorAssembly/)

---

# MySqlConnectorServiceCollectionExtensions.AddKeyedMySqlDataSource method (2 of 3)

Registers a [`MySqlDataSource`](../../MySqlDataSourceType/) and a [`MySqlConnection`](../../MySqlConnectionType/) in the IServiceCollection.

```csharp
public static IServiceCollection AddKeyedMySqlDataSource(this IServiceCollection serviceCollection, 
    object? serviceKey, string connectionString, 
    Action<IServiceProvider, MySqlDataSourceBuilder> dataSourceBuilderAction, 
    ServiceLifetime connectionLifetime = ServiceLifetime.Transient, 
    ServiceLifetime dataSourceLifetime = ServiceLifetime.Singleton)
```

| parameter | description |
| --- | --- |
| serviceCollection | The IServiceCollection to add services to. |
| serviceKey | The ServiceKey of the service. |
| connectionString | A MySQL connection string. |
| dataSourceBuilderAction | An action to configure the [`MySqlDataSourceBuilder`](../../MySqlDataSourceBuilderType/) for further customizations of the [`MySqlDataSource`](../../MySqlDataSourceType/). |
| connectionLifetime | The lifetime with which to register the [`MySqlConnection`](../../MySqlConnectionType/) in the container. Defaults to Transient. |
| dataSourceLifetime | The lifetime with which to register the [`MySqlDataSource`](../../MySqlDataSourceType/) service in the container. Defaults to Singleton. |

## Return Value

The same service collection so that multiple calls can be chained.

## Remarks

If the *serviceKey* is a `string`, it will automatically be used to initialize the data source name; this can be overridden by the *dataSourceBuilderAction* configuration action.

## See Also

* class [MySqlDataSourceBuilder](../../MySqlDataSourceBuilderType/)
* class [MySqlConnectorServiceCollectionExtensions](../../MySqlConnectorServiceCollectionExtensionsType/)
* namespace [MySqlConnector](../../MySqlConnectorServiceCollectionExtensionsType/)
* assembly [MySqlConnector](../../../MySqlConnectorAssembly/)

---

# MySqlConnectorServiceCollectionExtensions.AddKeyedMySqlDataSource method (3 of 3)

Registers a [`MySqlDataSource`](../../MySqlDataSourceType/) and a [`MySqlConnection`](../../MySqlConnectionType/) in the IServiceCollection.

```csharp
public static IServiceCollection AddKeyedMySqlDataSource(this IServiceCollection serviceCollection, 
    object? serviceKey, string connectionString, 
    Action<MySqlDataSourceBuilder> dataSourceBuilderAction, 
    ServiceLifetime connectionLifetime = ServiceLifetime.Transient, 
    ServiceLifetime dataSourceLifetime = ServiceLifetime.Singleton)
```

| parameter | description |
| --- | --- |
| serviceCollection | The IServiceCollection to add services to. |
| serviceKey | The ServiceKey of the service. |
| connectionString | A MySQL connection string. |
| dataSourceBuilderAction | An action to configure the [`MySqlDataSourceBuilder`](../../MySqlDataSourceBuilderType/) for further customizations of the [`MySqlDataSource`](../../MySqlDataSourceType/). |
| connectionLifetime | The lifetime with which to register the [`MySqlConnection`](../../MySqlConnectionType/) in the container. Defaults to Transient. |
| dataSourceLifetime | The lifetime with which to register the [`MySqlDataSource`](../../MySqlDataSourceType/) service in the container. Defaults to Singleton. |

## Return Value

The same service collection so that multiple calls can be chained.

## Remarks

If the *serviceKey* is a `string`, it will automatically be used to initialize the data source name; this can be overridden by the *dataSourceBuilderAction* configuration action.

## See Also

* class [MySqlDataSourceBuilder](../../MySqlDataSourceBuilderType/)
* class [MySqlConnectorServiceCollectionExtensions](../../MySqlConnectorServiceCollectionExtensionsType/)
* namespace [MySqlConnector](../../MySqlConnectorServiceCollectionExtensionsType/)
* assembly [MySqlConnector](../../../MySqlConnectorAssembly/)

<!-- DO NOT EDIT: generated by xmldocmd for MySqlConnector.dll -->
