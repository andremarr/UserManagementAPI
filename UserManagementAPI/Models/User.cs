namespace UserManagementAPI.Models;

public class User
{
    public int Id { get; set; }                         // Primary identifier
    public string FirstName { get; set; } = "";         // Required
    public string LastName { get; set; } = "";          // Required
    public string Email { get; set; } = "";             // Required, unique in this sample
    public string Department { get; set; } = "";        // Optional business field
    public string Role { get; set; } = "";              // Optional business field
    public bool IsActive { get; set; } = true;          // Soft status
}
