using System.Data;
using ClinicApi.DTOs;
using Microsoft.Data.SqlClient;

namespace ClinicApi.Services;

public class AppointmentService
{
    private readonly string _connectionString;

    public AppointmentService(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("DefaultConnection")!;
    }

    public async Task<List<AppointmentListDto>> GetAppointmentsAsync(string? status, string? patientLastName)
    {
        var result = new List<AppointmentListDto>();

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        await using var command = new SqlCommand("""
            SELECT
                a.IdAppointment,
                a.AppointmentDate,
                a.Status,
                a.Reason,
                p.FirstName + N' ' + p.LastName AS PatientFullName,
                p.Email AS PatientEmail
            FROM dbo.Appointments a
            JOIN dbo.Patients p ON p.IdPatient = a.IdPatient
            WHERE (@Status IS NULL OR a.Status = @Status)
              AND (@PatientLastName IS NULL OR p.LastName = @PatientLastName)
            ORDER BY a.AppointmentDate;
            """, connection);

        command.Parameters.Add("@Status", SqlDbType.NVarChar, 30).Value =
            status is null ? DBNull.Value : status;
        command.Parameters.Add("@PatientLastName", SqlDbType.NVarChar, 80).Value =
            patientLastName is null ? DBNull.Value : patientLastName;

        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result.Add(new AppointmentListDto
            {
                IdAppointment = reader.GetInt32(reader.GetOrdinal("IdAppointment")),
                AppointmentDate = reader.GetDateTime(reader.GetOrdinal("AppointmentDate")),
                Status = reader.GetString(reader.GetOrdinal("Status")),
                Reason = reader.GetString(reader.GetOrdinal("Reason")),
                PatientFullName = reader.GetString(reader.GetOrdinal("PatientFullName")),
                PatientEmail = reader.GetString(reader.GetOrdinal("PatientEmail"))
            });
        }

        return result;
    }

    public async Task<AppointmentDetailsDto?> GetAppointmentByIdAsync(int idAppointment)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        await using var command = new SqlCommand("""
            SELECT
                a.IdAppointment,
                a.AppointmentDate,
                a.Status,
                a.Reason,
                a.InternalNotes,
                a.CreatedAt,
                p.IdPatient,
                p.FirstName AS PatientFirstName,
                p.LastName AS PatientLastName,
                p.Email AS PatientEmail,
                p.PhoneNumber AS PatientPhoneNumber,
                d.IdDoctor,
                d.FirstName AS DoctorFirstName,
                d.LastName AS DoctorLastName,
                d.LicenseNumber AS DoctorLicenseNumber,
                s.Name AS Specialization
            FROM dbo.Appointments a
            JOIN dbo.Patients p ON p.IdPatient = a.IdPatient
            JOIN dbo.Doctors d ON d.IdDoctor = a.IdDoctor
            JOIN dbo.Specializations s ON s.IdSpecialization = d.IdSpecialization
            WHERE a.IdAppointment = @IdAppointment;
            """, connection);

        command.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;

        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return null;

        return new AppointmentDetailsDto
        {
            IdAppointment = reader.GetInt32(reader.GetOrdinal("IdAppointment")),
            AppointmentDate = reader.GetDateTime(reader.GetOrdinal("AppointmentDate")),
            Status = reader.GetString(reader.GetOrdinal("Status")),
            Reason = reader.GetString(reader.GetOrdinal("Reason")),
            InternalNotes = reader.IsDBNull(reader.GetOrdinal("InternalNotes"))
                ? null
                : reader.GetString(reader.GetOrdinal("InternalNotes")),
            CreatedAt = reader.GetDateTime(reader.GetOrdinal("CreatedAt")),
            IdPatient = reader.GetInt32(reader.GetOrdinal("IdPatient")),
            PatientFirstName = reader.GetString(reader.GetOrdinal("PatientFirstName")),
            PatientLastName = reader.GetString(reader.GetOrdinal("PatientLastName")),
            PatientEmail = reader.GetString(reader.GetOrdinal("PatientEmail")),
            PatientPhoneNumber = reader.GetString(reader.GetOrdinal("PatientPhoneNumber")),
            IdDoctor = reader.GetInt32(reader.GetOrdinal("IdDoctor")),
            DoctorFirstName = reader.GetString(reader.GetOrdinal("DoctorFirstName")),
            DoctorLastName = reader.GetString(reader.GetOrdinal("DoctorLastName")),
            DoctorLicenseNumber = reader.GetString(reader.GetOrdinal("DoctorLicenseNumber")),
            Specialization = reader.GetString(reader.GetOrdinal("Specialization"))
        };
    }

    public async Task<(int? newId, string? error, int statusCode)> CreateAppointmentAsync(CreateAppointmentRequestDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Reason))
            return (null, "Reason cannot be empty.", 400);

        if (dto.Reason.Length > 250)
            return (null, "Reason cannot exceed 250 characters.", 400);

        if (dto.AppointmentDate <= DateTime.UtcNow)
            return (null, "Appointment date must be in the future.", 400);

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        var patientActive = await CheckEntityActiveAsync(connection,
            "SELECT IsActive FROM dbo.Patients WHERE IdPatient = @Id", dto.IdPatient);
        if (patientActive is null)
            return (null, "Patient not found.", 404);
        if (!patientActive.Value)
            return (null, "Patient is not active.", 400);

        var doctorActive = await CheckEntityActiveAsync(connection,
            "SELECT IsActive FROM dbo.Doctors WHERE IdDoctor = @Id", dto.IdDoctor);
        if (doctorActive is null)
            return (null, "Doctor not found.", 404);
        if (!doctorActive.Value)
            return (null, "Doctor is not active.", 400);

        var conflict = await CheckDoctorConflictAsync(connection, dto.IdDoctor, dto.AppointmentDate, null);
        if (conflict)
            return (null, "Doctor already has a scheduled appointment at that time.", 409);

        await using var insertCmd = new SqlCommand("""
            INSERT INTO dbo.Appointments (IdPatient, IdDoctor, AppointmentDate, Status, Reason, InternalNotes)
            OUTPUT INSERTED.IdAppointment
            VALUES (@IdPatient, @IdDoctor, @AppointmentDate, N'Scheduled', @Reason, NULL);
            """, connection);

        insertCmd.Parameters.Add("@IdPatient", SqlDbType.Int).Value = dto.IdPatient;
        insertCmd.Parameters.Add("@IdDoctor", SqlDbType.Int).Value = dto.IdDoctor;
        insertCmd.Parameters.Add("@AppointmentDate", SqlDbType.DateTime2).Value = dto.AppointmentDate;
        insertCmd.Parameters.Add("@Reason", SqlDbType.NVarChar, 250).Value = dto.Reason;

        var newId = (int)(await insertCmd.ExecuteScalarAsync())!;
        return (newId, null, 201);
    }

    public async Task<(bool found, string? error, int statusCode)> UpdateAppointmentAsync(int idAppointment, UpdateAppointmentRequestDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Reason))
            return (true, "Reason cannot be empty.", 400);

        if (dto.Reason.Length > 250)
            return (true, "Reason cannot exceed 250 characters.", 400);

        var allowedStatuses = new[] { "Scheduled", "Completed", "Cancelled" };
        if (!allowedStatuses.Contains(dto.Status))
            return (true, "Status must be one of: Scheduled, Completed, Cancelled.", 400);

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        await using var existingCmd = new SqlCommand("""
            SELECT Status, AppointmentDate FROM dbo.Appointments WHERE IdAppointment = @IdAppointment;
            """, connection);
        existingCmd.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;

        string? existingStatus = null;
        DateTime existingDate = default;

        await using (var reader = await existingCmd.ExecuteReaderAsync())
        {
            if (!await reader.ReadAsync())
                return (false, null, 404);
            existingStatus = reader.GetString(reader.GetOrdinal("Status"));
            existingDate = reader.GetDateTime(reader.GetOrdinal("AppointmentDate"));
        }

        if (existingStatus == "Completed" && dto.AppointmentDate != existingDate)
            return (true, "Cannot change the date of a completed appointment.", 409);

        var patientActive = await CheckEntityActiveAsync(connection,
            "SELECT IsActive FROM dbo.Patients WHERE IdPatient = @Id", dto.IdPatient);
        if (patientActive is null)
            return (true, "Patient not found.", 404);
        if (!patientActive.Value)
            return (true, "Patient is not active.", 400);

        var doctorActive = await CheckEntityActiveAsync(connection,
            "SELECT IsActive FROM dbo.Doctors WHERE IdDoctor = @Id", dto.IdDoctor);
        if (doctorActive is null)
            return (true, "Doctor not found.", 404);
        if (!doctorActive.Value)
            return (true, "Doctor is not active.", 400);

        if (dto.AppointmentDate != existingDate)
        {
            var conflict = await CheckDoctorConflictAsync(connection, dto.IdDoctor, dto.AppointmentDate, idAppointment);
            if (conflict)
                return (true, "Doctor already has a scheduled appointment at that time.", 409);
        }

        await using var updateCmd = new SqlCommand("""
            UPDATE dbo.Appointments
            SET IdPatient = @IdPatient,
                IdDoctor = @IdDoctor,
                AppointmentDate = @AppointmentDate,
                Status = @Status,
                Reason = @Reason,
                InternalNotes = @InternalNotes
            WHERE IdAppointment = @IdAppointment;
            """, connection);

        updateCmd.Parameters.Add("@IdPatient", SqlDbType.Int).Value = dto.IdPatient;
        updateCmd.Parameters.Add("@IdDoctor", SqlDbType.Int).Value = dto.IdDoctor;
        updateCmd.Parameters.Add("@AppointmentDate", SqlDbType.DateTime2).Value = dto.AppointmentDate;
        updateCmd.Parameters.Add("@Status", SqlDbType.NVarChar, 30).Value = dto.Status;
        updateCmd.Parameters.Add("@Reason", SqlDbType.NVarChar, 250).Value = dto.Reason;
        updateCmd.Parameters.Add("@InternalNotes", SqlDbType.NVarChar, 500).Value =
            dto.InternalNotes is null ? DBNull.Value : dto.InternalNotes;
        updateCmd.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;

        await updateCmd.ExecuteNonQueryAsync();
        return (true, null, 200);
    }

    public async Task<(bool found, string? error, int statusCode)> DeleteAppointmentAsync(int idAppointment)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        await using var checkCmd = new SqlCommand("""
            SELECT Status FROM dbo.Appointments WHERE IdAppointment = @IdAppointment;
            """, connection);
        checkCmd.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;

        var statusObj = await checkCmd.ExecuteScalarAsync();
        if (statusObj is null or DBNull)
            return (false, null, 404);

        var status = (string)statusObj;
        if (status == "Completed")
            return (true, "Cannot delete a completed appointment.", 409);

        await using var deleteCmd = new SqlCommand("""
            DELETE FROM dbo.Appointments WHERE IdAppointment = @IdAppointment;
            """, connection);
        deleteCmd.Parameters.Add("@IdAppointment", SqlDbType.Int).Value = idAppointment;

        await deleteCmd.ExecuteNonQueryAsync();
        return (true, null, 204);
    }

    private static async Task<bool?> CheckEntityActiveAsync(SqlConnection connection, string sql, int id)
    {
        await using var cmd = new SqlCommand(sql, connection);
        cmd.Parameters.Add("@Id", SqlDbType.Int).Value = id;
        var result = await cmd.ExecuteScalarAsync();
        if (result is null or DBNull)
            return null;
        return (bool)result;
    }

    private static async Task<bool> CheckDoctorConflictAsync(SqlConnection connection, int idDoctor, DateTime appointmentDate, int? excludeIdAppointment)
    {
        await using var cmd = new SqlCommand("""
            SELECT COUNT(1)
            FROM dbo.Appointments
            WHERE IdDoctor = @IdDoctor
              AND AppointmentDate = @AppointmentDate
              AND Status = N'Scheduled'
              AND (@ExcludeId IS NULL OR IdAppointment <> @ExcludeId);
            """, connection);

        cmd.Parameters.Add("@IdDoctor", SqlDbType.Int).Value = idDoctor;
        cmd.Parameters.Add("@AppointmentDate", SqlDbType.DateTime2).Value = appointmentDate;
        cmd.Parameters.Add("@ExcludeId", SqlDbType.Int).Value =
            excludeIdAppointment.HasValue ? excludeIdAppointment.Value : DBNull.Value;

        var count = (int)(await cmd.ExecuteScalarAsync())!;
        return count > 0;
    }
}
