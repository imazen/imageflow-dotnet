// Prototypes from imazen/imageflow v2.3.1-rc01 (0635e3863f950fa58c227eaec1d4b957e0f42fdc)
// bindings/headers/imageflow_default.h advertises ABI 3.2. The bindings target 3.1,
// excluding imageflow_context_take_output_buffer and imageflow_buffer_free.
bool imageflow_abi_compatible(uint32_t imageflow_abi_ver_major,
                              uint32_t imageflow_abi_ver_minor);
uint32_t imageflow_abi_version_major(void);
uint32_t imageflow_abi_version_minor(void);
bool imageflow_context_add_input_buffer(struct imageflow_context *context,
                                        int32_t io_id,
                                        const uint8_t *buffer,
                                        size_t buffer_byte_count,
                                        enum imageflow_lifetime lifetime);
bool imageflow_context_add_output_buffer(struct imageflow_context *context,
                                         int32_t io_id);
bool imageflow_context_begin_terminate(struct imageflow_context *context);
struct imageflow_context *imageflow_context_create(uint32_t imageflow_abi_ver_major,
                                            uint32_t imageflow_abi_ver_minor);
void imageflow_context_destroy(struct imageflow_context *context);
int32_t imageflow_context_error_as_exit_code(struct imageflow_context *context);
int32_t imageflow_context_error_as_http_code(struct imageflow_context *context);
int32_t imageflow_context_error_code(struct imageflow_context *context);
bool imageflow_context_error_recoverable(struct imageflow_context *context);
bool imageflow_context_error_try_clear(struct imageflow_context *context);
bool imageflow_context_error_write_to_buffer(struct imageflow_context *context,
                                             char *buffer,
                                             size_t buffer_length,
                                             size_t *bytes_written);
bool imageflow_context_get_output_buffer_by_id(struct imageflow_context *context,
                                               int32_t io_id,
                                               const uint8_t **result_buffer,
                                               size_t *result_buffer_length);
bool imageflow_context_has_error(struct imageflow_context *context);
void *imageflow_context_memory_allocate(struct imageflow_context *context,
                                        size_t bytes,
                                        const char *filename,
                                        int32_t line);
bool imageflow_context_memory_free(struct imageflow_context *context,
                                   void *pointer,
                                   const char *_filename,
                                   int32_t _line);
bool imageflow_context_print_and_exit_if_error(struct imageflow_context *context);
void imageflow_context_request_cancellation(struct imageflow_context *context);
const struct imageflow_json_response *imageflow_context_send_json(struct imageflow_context *context,
                                                const char *method,
                                                const uint8_t *json_buffer,
                                                size_t json_buffer_size);
bool imageflow_json_response_destroy(struct imageflow_context *context,
                                     struct imageflow_json_response *response);
bool imageflow_json_response_read(struct imageflow_context *context,
                                  const struct imageflow_json_response *response_in,
                                  int64_t *status_as_http_code_out,
                                  const uint8_t **buffer_utf8_no_nulls_out,
                                  size_t *buffer_size_out);
