using System.Reflection;

namespace MySqlConnector.Tests;

public class MySqlDataSourceTests
{
	[Fact]
	public void NameIsPublic()
	{
		// The test assembly has InternalsVisibleTo, so a direct access to
		// dataSource.Name would compile (and pass) even while Name is internal.
		// Assert public visibility explicitly via reflection instead.
		var property = typeof(MySqlDataSource).GetProperty("Name");
		Assert.NotNull(property);
		Assert.True(property.GetMethod?.IsPublic, "MySqlDataSource.Name must be public.");
	}

	[Fact]
	public void NameReturnsValueSetWithUseName()
	{
		using var dataSource = new MySqlDataSourceBuilder("Server=localhost;User ID=test")
			.UseName("tenant-abc")
			.Build();

		Assert.Equal("tenant-abc", dataSource.Name);
	}

	[Fact]
	public void NameIsNullWhenUseNameNotCalled()
	{
		using var dataSource = new MySqlDataSourceBuilder("Server=localhost;User ID=test")
			.Build();

		Assert.Null(dataSource.Name);
	}
}
