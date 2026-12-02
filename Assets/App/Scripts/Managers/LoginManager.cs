using ArInventory.Network;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>Обрабатывает ввод в форме выбора отдела, настроенной в LoginScene.</summary>
public class LoginManager : MonoBehaviour
{
    [SerializeField] private TMP_Dropdown departmentDropdown;
    [SerializeField] private TMP_InputField passwordInput;
    [SerializeField] private TMP_Text loginStatusText;
    private bool signInPending;

    // Метод назначен кнопке «Войти» в Inspector.
    public void SignIn()
    {
        if (signInPending)
            return;

        string department = departmentDropdown.options[departmentDropdown.value].text;
        string departmentCode = SessionManager.GetDepartmentCode(department);
        if (departmentCode == null)
        {
            loginStatusText.text = "Выберите отдел.";
            return;
        }

        if (string.IsNullOrEmpty(passwordInput.text))
        {
            loginStatusText.text = "Введите пароль.";
            return;
        }

        signInPending = true;
        loginStatusText.text = "Проверяем пароль…";
        string password = passwordInput.text;
        passwordInput.text = string.Empty;
        InventoryApiClient.SignInDepartment(this, departmentCode, password,
            () =>
            {
                SessionManager.SetDepartment(departmentCode, department);
                SceneManager.LoadScene("StartScene");
            },
            error =>
            {
                signInPending = false;
                loginStatusText.text = error;
            });
    }
}
