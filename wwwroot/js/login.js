(() => {
  const form = document.getElementById('login-form');
  const submitButton = document.getElementById('submit-button');
  const password = document.getElementById('password');
  const toggle = document.getElementById('password-toggle');
  const fields = [
    { input: document.getElementById('username'), message: 'Enter your user ID.' },
    { input: password, message: 'Enter your password.' }
  ];

  const validate = ({ input, message }) => {
    const error = document.getElementById(`${input.id}-error`);
    const invalid = input.value.trim() === '';
    input.setAttribute('aria-invalid', invalid ? 'true' : 'false');
    error.textContent = invalid ? message : '';
    return !invalid;
  };

  fields.forEach((field) => {
    field.input.addEventListener('input', () => validate(field));
    field.input.addEventListener('blur', () => validate(field));
  });

  toggle.addEventListener('click', () => {
    const show = password.type === 'password';
    password.type = show ? 'text' : 'password';
    toggle.setAttribute('aria-pressed', show ? 'true' : 'false');
    toggle.setAttribute('aria-label', show ? 'Hide password' : 'Show password');
    password.focus();
  });

  form.addEventListener('submit', (event) => {
    if (submitButton.disabled) {
      event.preventDefault();
      return;
    }

    const valid = fields.map(validate).every(Boolean);
    if (!valid) {
      event.preventDefault();
      fields.find((field) => field.input.getAttribute('aria-invalid') === 'true')?.input.focus();
      return;
    }

    submitButton.disabled = true;
    submitButton.classList.add('loading');
    submitButton.setAttribute('aria-busy', 'true');
  });
})();
